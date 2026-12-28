using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Newtonsoft.Json.Linq;
using VRCX.Agent.Core;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.Shared;

namespace VRCX.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    // --- Local Disk SWR Cache Engine (Per cloudOrigin + accountId) ---
    private DesktopSwrCacheService _swrCache = new();
    private long _swrSessionEpoch;
    private int _cloudSyncIntervalSeconds = 60;
    private Action<string, string>? _sessionCookieUpdatedHandler;
    public DesktopSwrCacheService SwrCache => _swrCache;

    public long CurrentSwrSessionEpoch => Interlocked.Read(ref _swrSessionEpoch);
    public long BumpSwrSessionEpoch()
    {
        long epoch = Interlocked.Increment(ref _swrSessionEpoch);
        OnPropertyChanged(nameof(CurrentSwrSessionEpoch));
        return epoch;
    }

    public bool IsSwrContextValid(string capturedScope, long capturedSessionEpoch)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        if (Interlocked.Read(ref _swrSessionEpoch) != capturedSessionEpoch) return false;
        if (!IsCloudAuthenticated) return false;
        return string.Equals(CurrentSwrScopeKey, capturedScope, StringComparison.Ordinal);
    }

    private void MarkSwrCacheStatsDirty()
    {
        if (string.Equals(ActiveNavKey, "settings", StringComparison.OrdinalIgnoreCase) && IsSettingsAdvancedTab)
        {
            RefreshSwrCacheStats();
        }
    }

    /// <summary>Allows unit tests to inject an isolated temporary SWR cache directory.</summary>
    public void OverrideSwrCacheForTesting(DesktopSwrCacheService cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        if (!ReferenceEquals(_swrCache, cache))
        {
            try { _swrCache.Dispose(); } catch { }
            _swrCache = cache;
        }
        RefreshSwrCacheStats();
    }

    public string CurrentSwrScopeKey =>
        DesktopSwrCacheService.BuildScopeKey(_config?.CloudUrl, CurrentUser?.UserId);

    [ObservableProperty] private int _swrCacheEntryCount;
    [ObservableProperty] private string _swrCacheSizeText = "0 B";
    [ObservableProperty] private string _swrCacheStatusNote = "已启用：启动与切页秒开本地缓存，后台静默校验更新";

    // --- Cloud Presence & Uptime Heartbeat (1:1 Web cloudState.js + StatusBar.vue) ---
    private DispatcherTimer? _cloudUptimeTimer;
    private EventHandler? _cloudUptimeTickHandler;
    private int _cloudPresenceSyncInFlight;
    private bool _localVrcRunning;
    private bool _localSteamVrRunning;
    private DateTimeOffset? _localVrcStartedAtUtc;
    private DateTimeOffset? _localSteamVrStartedAtUtc;
    private readonly HashSet<string> _cloudWsAgentsOnline = new(StringComparer.Ordinal);
    private readonly HashSet<string> _cloudHttpAgentsOnline = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _cloudDeviceLastSeenMs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CloudDevicePresenceEntry> _cloudDeviceStates = new(StringComparer.Ordinal);
    private DateTimeOffset? _aggregatedVrcStartedAtUtc;
    private DateTimeOffset? _aggregatedSteamVrStartedAtUtc;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOnlineCloudAgent))]
    [NotifyPropertyChangedFor(nameof(StatusBarCloudLabel))]
    [NotifyPropertyChangedFor(nameof(StatusBarCloudTooltip))]
    private int _onlineCloudAgentCount;

    public bool HasOnlineCloudAgent => IsCloudConnected && OnlineCloudAgentCount > 0;
    public string StatusBarCloudLabel => HasOnlineCloudAgent ? _locale["status.cloud_win"] : _locale["status.cloud_idle"];
    public string StatusBarCloudTooltip => HasOnlineCloudAgent
        ? $"云端已连接（{OnlineCloudAgentCount} 台 VRCXD 伴侣/内置插件在线，实时同步 VRChat / SteamVR 状态）"
        : (IsCloudConnected ? "云端已连接（当前无在线 VRCXD 伴侣或内置插件）" : "未连接云端");

    [ObservableProperty] private string _vrcSessionDurationText = string.Empty;
    [ObservableProperty] private string _steamVrSessionDurationText = string.Empty;
    public bool ShowVrcSessionDuration => VrcRunning && !string.IsNullOrWhiteSpace(VrcSessionDurationText);
    public bool ShowSteamVrSessionDuration => SteamVrRunning && !string.IsNullOrWhiteSpace(SteamVrSessionDurationText);

    partial void OnVrcRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowVrcSessionDuration));
        RefreshPresenceDurationTexts();
    }

    partial void OnSteamVrRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSteamVrSessionDuration));
        RefreshPresenceDurationTexts();
    }

    partial void OnIsCloudConnectedChanged(bool value)
    {
        OnPropertyChanged(nameof(HasOnlineCloudAgent));
        OnPropertyChanged(nameof(StatusBarCloudLabel));
        OnPropertyChanged(nameof(StatusBarCloudTooltip));
    }

    // Called by MainViewModel constructor
    private void InitializeCloudPresenceAndSwr()
    {
        _sessionCookieUpdatedHandler = (origin, updatedCookie) => PersistUpdatedCloudSessionCookie(origin, updatedCookie);
        _cloud.SessionCookieUpdated += _sessionCookieUpdatedHandler;
        RefreshSwrCacheStats();
        _cloudUptimeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _cloudUptimeTickHandler = async (_, _) =>
        {
            try
            {
                if (Volatile.Read(ref _disposed) != 0 || !IsCloudAuthenticated || !_config.IsConfigured) return;
                await PulseCloudPresenceAndUptimeAsync(silent: true);
            }
            catch { /* non-fatal periodic timer tick */ }
        };
        _cloudUptimeTimer.Tick += _cloudUptimeTickHandler;
        _cloudUptimeTimer.Start();
    }

    private void PersistUpdatedCloudSessionCookie(string sourceOrigin, string updatedCookie)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(sourceOrigin)) return;
        try
        {
            lock (_configSaveLock)
            {
                DesktopConfig cfg = _configStore.LoadConfig();
                if (!HmacSigner.IsSameCloudOrigin(cfg.CloudUrl, sourceOrigin)) return;
                string normalizedCookie = updatedCookie ?? string.Empty;
                if (!string.Equals(cfg.CloudSessionCookie, normalizedCookie, StringComparison.Ordinal))
                {
                    cfg.CloudSessionCookie = normalizedCookie;
                    _configStore.SaveConfig(cfg);
                    _config = cfg.Clone();
                }
            }
        }
        catch { /* non-fatal cookie persistence */ }
    }

    private void DisposeCloudPresenceTimer()
    {
        if (_sessionCookieUpdatedHandler != null)
        {
            try { _cloud.SessionCookieUpdated -= _sessionCookieUpdatedHandler; } catch { /* ignore */ }
            _sessionCookieUpdatedHandler = null;
        }
        if (_cloudUptimeTimer == null) return;
        try
        {
            _cloudUptimeTimer.Stop();
            if (_cloudUptimeTickHandler != null) _cloudUptimeTimer.Tick -= _cloudUptimeTickHandler;
        }
        catch { /* ignore */ }
        _cloudUptimeTimer = null;
        _cloudUptimeTickHandler = null;
    }

    public void UpdateLocalHardwarePresence(bool localVrc, bool localSteamVr)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (localVrc && !_localVrcRunning) _localVrcStartedAtUtc = now;
        else if (!localVrc) _localVrcStartedAtUtc = null;

        if (localSteamVr && !_localSteamVrRunning) _localSteamVrStartedAtUtc = now;
        else if (!localSteamVr) _localSteamVrStartedAtUtc = null;

        bool localVrcChanged = _localVrcRunning != localVrc;
        _localVrcRunning = localVrc;
        _localSteamVrRunning = localSteamVr;
        RecomputeAggregatedGamePresence();
        if (localVrcChanged)
        {
            foreach (ChatAgentDeviceItem d in ChatAgentDevices)
            {
                if (d.IsLocalDirectOption)
                {
                    d.VrcRunning = localVrc;
                }
            }
            NotifyChatDeviceDerivedProperties();
        }
    }

    public void ApplyCloudPresenceSnapshot(CloudPresenceSnapshot snap, bool mergeConfigs = false)
    {
        if (snap == null) return;

        if (snap.TotalUptimeSeconds > 0)
        {
            _totalUptimeBaseSeconds = snap.TotalUptimeSeconds;
            _totalUptimeSyncedAt = DateTimeOffset.UtcNow;
        }
        if (snap.IsStandaloneServer)
        {
            ApplyStandaloneServerMode(true);
        }
        if (snap.SyncIntervalSeconds is >= 30 and <= 3600)
        {
            _cloudSyncIntervalSeconds = snap.SyncIntervalSeconds;
        }
        if (!snap.IsStandaloneServer && snap.WebSyncIntervalSeconds is >= 60 and <= 3600)
        {
            bool prev = _suppressCloudSettingsSync;
            _suppressCloudSettingsSync = true;
            try { CloudWebSyncIntervalSeconds = snap.WebSyncIntervalSeconds; }
            finally { _suppressCloudSettingsSync = prev; }
        }

        _cloudWsAgentsOnline.Clear();
        foreach (string id in snap.WsAgentsOnline) _cloudWsAgentsOnline.Add(id);
        _cloudHttpAgentsOnline.Clear();
        foreach (string id in snap.HttpAgentsOnline) _cloudHttpAgentsOnline.Add(id);

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var kv in snap.DeviceLastSeenMs)
        {
            if (!_cloudDeviceLastSeenMs.TryGetValue(kv.Key, out long prevMs) || kv.Value >= prevMs)
            {
                _cloudDeviceLastSeenMs[kv.Key] = kv.Value;
            }
        }
        foreach (string id in snap.HttpAgentsOnline)
        {
            if (!_cloudDeviceLastSeenMs.ContainsKey(id))
            {
                _cloudDeviceLastSeenMs[id] = nowMs;
            }
        }
        foreach (var kv in snap.DeviceStates)
        {
            if (_cloudDeviceStates.TryGetValue(kv.Key, out CloudDevicePresenceEntry? existing) &&
                existing.UpdatedAtUtc > DateTimeOffset.MinValue &&
                kv.Value.UpdatedAtUtc > DateTimeOffset.MinValue &&
                kv.Value.UpdatedAtUtc < existing.UpdatedAtUtc)
            {
                // Ignore stale out-of-order state snapshots (1:1 Web cloudState.js:456-462)
                continue;
            }
            _cloudDeviceStates[kv.Key] = kv.Value;
        }

        if (mergeConfigs && snap.Configs.Count > 0)
        {
            ApplyCloudConfigsDictionary(snap.Configs);
        }

        RecomputeAggregatedGamePresence();
    }

    public void MergeChatDevicesIntoCloudPresence(IEnumerable<ChatAgentDeviceItem> devices)
    {
        if (devices == null) return;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        long nowMs = now.ToUnixTimeMilliseconds();
        foreach (ChatAgentDeviceItem d in devices)
        {
            // Never merge the desktop-only "__local__" virtual option into cloud companion presence counts or VrcRunning state.
            if (string.IsNullOrWhiteSpace(d.DeviceId) ||
                d.IsLocalDirectOption ||
                string.Equals(d.DeviceId, ChatAgentDeviceItem.LocalDirectVirtualId, StringComparison.Ordinal))
            {
                continue;
            }
            if (d.RealtimeConnected)
            {
                _cloudWsAgentsOnline.Add(d.DeviceId);
            }
            else
            {
                _cloudWsAgentsOnline.Remove(d.DeviceId);
            }

            if (d.Online)
            {
                _cloudHttpAgentsOnline.Add(d.DeviceId);
                _cloudDeviceLastSeenMs[d.DeviceId] = nowMs;
            }
            else
            {
                _cloudHttpAgentsOnline.Remove(d.DeviceId);
                if (!d.RealtimeConnected)
                {
                    _cloudDeviceLastSeenMs.Remove(d.DeviceId);
                }
            }

            // Never fabricate a fresh UpdatedAtUtc or keep running flags alive for offline companions
            if (!d.RealtimeConnected && !d.Online)
            {
                continue;
            }

            if (!_cloudDeviceStates.TryGetValue(d.DeviceId, out CloudDevicePresenceEntry? existing))
            {
                existing = new CloudDevicePresenceEntry { DeviceId = d.DeviceId };
                _cloudDeviceStates[d.DeviceId] = existing;
            }
            existing.VrcRunning = d.VrcRunning;
            if (d.VrcRunning && !existing.VrcStartedAtUtc.HasValue) existing.VrcStartedAtUtc = now;
            else if (!d.VrcRunning) existing.VrcStartedAtUtc = null;
            existing.UpdatedAtUtc = now;
        }
        RecomputeAggregatedGamePresence();
    }

    public void RecomputeAggregatedGamePresence()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        long nowMs = now.ToUnixTimeMilliseconds();
        // Exact 1:1 Web `src/ipc-web/cloudState.js:247-290` online recency window: max(syncInterval * 3, 300)s
        long httpAliveWindowMs = Math.Max(Math.Clamp(_cloudSyncIntervalSeconds, 30, 3600) * 3L, 300L) * 1000L;

        var onlineSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in _cloudWsAgentsOnline) onlineSet.Add(id);
        foreach (string id in _cloudHttpAgentsOnline) onlineSet.Add(id);
        foreach (var kv in _cloudDeviceLastSeenMs)
        {
            if (nowMs - kv.Value <= httpAliveWindowMs)
            {
                onlineSet.Add(kv.Key);
            }
        }
        foreach (ChatAgentDeviceItem d in ChatAgentDevices)
        {
            if (d.IsLocalDirectOption ||
                string.Equals(d.DeviceId, ChatAgentDeviceItem.LocalDirectVirtualId, StringComparison.Ordinal))
            {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(d.DeviceId) && (d.RealtimeConnected || d.Online))
            {
                onlineSet.Add(d.DeviceId);
            }
        }

        bool cloudVrc = false;
        bool cloudSteamVr = false;
        DateTimeOffset? earliestVrcStart = _localVrcRunning ? _localVrcStartedAtUtc : null;
        DateTimeOffset? earliestSteamStart = _localSteamVrRunning ? _localSteamVrStartedAtUtc : null;

        // Strictly aggregate ONLY currently online companions so historical offline device states never light green
        foreach (string onlineDeviceId in onlineSet)
        {
            if (!_cloudDeviceStates.TryGetValue(onlineDeviceId, out CloudDevicePresenceEntry? st) || st == null)
            {
                continue;
            }
            if (st.VrcRunning)
            {
                cloudVrc = true;
                DateTimeOffset start = st.VrcStartedAtUtc ?? (st.UpdatedAtUtc > DateTimeOffset.MinValue ? st.UpdatedAtUtc : now);
                if (!earliestVrcStart.HasValue || start < earliestVrcStart.Value) earliestVrcStart = start;
            }
            if (st.SteamVrRunning)
            {
                cloudSteamVr = true;
                DateTimeOffset start = st.SteamVrStartedAtUtc ?? (st.UpdatedAtUtc > DateTimeOffset.MinValue ? st.UpdatedAtUtc : now);
                if (!earliestSteamStart.HasValue || start < earliestSteamStart.Value) earliestSteamStart = start;
            }
        }

        // Also honor local running sync plugin as an online companion when connected to cloud
        int effectiveAgents = onlineSet.Count;
        if (effectiveAgents == 0 && PluginRunning && IsCloudConnected)
        {
            effectiveAgents = 1;
        }

        OnlineCloudAgentCount = effectiveAgents;
        bool mergedVrc = _localVrcRunning || cloudVrc;
        bool mergedSteam = _localSteamVrRunning || cloudSteamVr;

        _aggregatedVrcStartedAtUtc = mergedVrc ? (earliestVrcStart ?? _aggregatedVrcStartedAtUtc ?? now) : null;
        _aggregatedSteamVrStartedAtUtc = mergedSteam ? (earliestSteamStart ?? _aggregatedSteamVrStartedAtUtc ?? now) : null;

        bool changed = VrcRunning != mergedVrc || SteamVrRunning != mergedSteam;
        VrcRunning = mergedVrc;
        SteamVrRunning = mergedSteam;
        RefreshPresenceDurationTexts();
        if (changed)
        {
            UpdateLocalDiscordFromState();
        }
    }

    internal void RefreshPresenceDurationTexts()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        VrcSessionDurationText = VrcRunning && _aggregatedVrcStartedAtUtc.HasValue
            ? FormatCompactPresenceDuration(now - _aggregatedVrcStartedAtUtc.Value)
            : string.Empty;
        SteamVrSessionDurationText = SteamVrRunning && _aggregatedSteamVrStartedAtUtc.HasValue
            ? FormatCompactPresenceDuration(now - _aggregatedSteamVrStartedAtUtc.Value)
            : string.Empty;
        OnPropertyChanged(nameof(ShowVrcSessionDuration));
        OnPropertyChanged(nameof(ShowSteamVrSessionDuration));
    }

    public static string FormatCompactPresenceDuration(TimeSpan elapsed)
    {
        if (elapsed.TotalSeconds < 0) elapsed = TimeSpan.Zero;
        int totalHours = (int)elapsed.TotalHours;
        if (totalHours > 0) return $"{totalHours}h {elapsed.Minutes:00}m";
        if (elapsed.Minutes > 0) return $"{elapsed.Minutes}m";
        return $"{elapsed.Seconds}s";
    }

    public void ResetCloudPresenceState()
    {
        _cloudWsAgentsOnline.Clear();
        _cloudHttpAgentsOnline.Clear();
        _cloudDeviceLastSeenMs.Clear();
        _cloudDeviceStates.Clear();
        _aggregatedVrcStartedAtUtc = null;
        _aggregatedSteamVrStartedAtUtc = null;
        OnlineCloudAgentCount = 0;
        RecomputeAggregatedGamePresence();
        ClearSensitiveSecurityState();
        ResetCloudNumericSettingsToDefaults();
    }

    public void ResetCloudNumericSettingsToDefaults()
    {
        bool prev = _suppressCloudSettingsSync;
        _suppressCloudSettingsSync = true;
        try
        {
            ProfileBackgroundOpacity = 0.5;
            SyncNumericText(ref _profileBackgroundOpacityText, "0.50", nameof(ProfileBackgroundOpacityText));
            RecentActionCooldownMinutes = 5;
            SyncNumericText(ref _recentActionCooldownMinutesText, "5", nameof(RecentActionCooldownMinutesText));
            CloudTwoFactorTrustDays = 7;
            SyncNumericText(ref _cloudTwoFactorTrustDaysText, "7", nameof(CloudTwoFactorTrustDaysText));
            CloudStaticPasscodeTrustDays = 7;
            SyncNumericText(ref _cloudStaticPasscodeTrustDaysText, "7", nameof(CloudStaticPasscodeTrustDaysText));
            CloudMigrationConcurrency = 2;
            SyncNumericText(ref _cloudMigrationConcurrencyText, "2", nameof(CloudMigrationConcurrencyText));
            B2ThresholdGb = 9;
            SyncNumericText(ref _b2ThresholdGbText, "9", nameof(B2ThresholdGbText));

            int localThreshold = Math.Clamp(_config.AutoChangeStatusPlayerThreshold <= 0 ? 8 : _config.AutoChangeStatusPlayerThreshold, 1, 80);
            AutoStatusPlayerThreshold = localThreshold;
            SyncAutoStatusPlayerThresholdText();
        }
        finally
        {
            _suppressCloudSettingsSync = prev;
        }
    }

    public async Task RefreshCloudCorePresenceAsync(bool hydrateConfigs = true)
    {
        if (!_config.IsConfigured || !IsCloudAuthenticated || Volatile.Read(ref _disposed) != 0) return;
        string scope = CurrentSwrScopeKey;
        long sessionEpoch = CurrentSwrSessionEpoch;
        if (!string.IsNullOrEmpty(scope) &&
            _swrCache.TryRead<CloudPresenceSnapshot>(scope, "cloud_presence", out var cachedSnap, out _) &&
            cachedSnap != null)
        {
            ApplyCloudPresenceSnapshot(cachedSnap, mergeConfigs: hydrateConfigs);
        }

        try
        {
            CloudPresenceSnapshot snap = await _cloud.FetchCloudCorePresenceAsync(_config, SnapshotLifeToken());
            if (Interlocked.Read(ref _swrSessionEpoch) != sessionEpoch || !IsCloudAuthenticated) return;
            ApplyCloudPresenceSnapshot(snap, mergeConfigs: hydrateConfigs);
            if (!string.IsNullOrEmpty(scope) && IsSwrContextValid(scope, sessionEpoch))
            {
                // Strip any potential secret-bearing keys from cached configs dictionary before writing disk cache
                var safeSnap = new CloudPresenceSnapshot
                {
                    SyncIntervalSeconds = snap.SyncIntervalSeconds,
                    WebSyncIntervalSeconds = snap.WebSyncIntervalSeconds,
                    TotalUptimeSeconds = snap.TotalUptimeSeconds,
                    WsAgentsOnline = snap.WsAgentsOnline,
                    HttpAgentsOnline = snap.HttpAgentsOnline,
                    DeviceLastSeenMs = snap.DeviceLastSeenMs,
                    DeviceStates = snap.DeviceStates
                };
                _swrCache.WriteIfChanged(scope, "cloud_presence", safeSnap, out _);
                MarkSwrCacheStatsDirty();
            }
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (OperationCanceledException) { /* ignore */ }
        catch { /* non-fatal presence refresh */ }
    }

    public async Task PulseCloudPresenceAndUptimeAsync(bool silent = false)
    {
        if (!_config.IsConfigured || !IsCloudAuthenticated || Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.CompareExchange(ref _cloudPresenceSyncInFlight, 1, 0) != 0) return;
        long sessionEpoch = CurrentSwrSessionEpoch;
        try
        {
            CloudPresenceSnapshot snap = await _cloud.PulseCloudUptimeAndPresenceAsync(_config, isClosing: false, SnapshotLifeToken());
            if (Interlocked.Read(ref _swrSessionEpoch) != sessionEpoch || !IsCloudAuthenticated) return;
            ApplyCloudPresenceSnapshot(snap, mergeConfigs: false);
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex)
        {
            if (!silent) HandleCloudOrGeneralError(ex);
        }
        finally
        {
            Interlocked.Exchange(ref _cloudPresenceSyncInFlight, 0);
        }
    }

    // --- 9-Tab Cloud Settings Properties & Commands (1:1 Web Settings.vue) ---
    private bool _suppressCloudSettingsSync;

    // Tab 1: System (Web Sync Interval + Legal)
    [ObservableProperty] private int _cloudWebSyncIntervalSeconds = 300;
    public string CloudWebSyncIntervalTag
    {
        get => CloudWebSyncIntervalSeconds.ToString(CultureInfo.InvariantCulture);
        set
        {
            if (int.TryParse(value, out int parsed))
            {
                int clamped = Math.Clamp(parsed, 60, 3600);
                if (CloudWebSyncIntervalSeconds != clamped)
                {
                    CloudWebSyncIntervalSeconds = clamped;
                    OnPropertyChanged(nameof(CloudWebSyncIntervalTag));
                    if (!_suppressCloudSettingsSync && !_isHydratingConfig)
                    {
                        _ = SaveCloudConfigKeyQuietlyAsync("cloud:webSyncIntervalSeconds", clamped.ToString(CultureInfo.InvariantCulture), "云端同步频率已更新");
                    }
                }
            }
        }
    }

    partial void OnCloudWebSyncIntervalSecondsChanged(int value)
    {
        OnPropertyChanged(nameof(CloudWebSyncIntervalTag));
    }

    // Tab 2: Security (2FA TOTP / Static Passphrase / Emergency Backup Tokens)
    [ObservableProperty] private bool _isCloudSecurityLoading;
    [ObservableProperty] private string _cloudSecurityStatusMessage = string.Empty;
    [ObservableProperty] private bool _cloudTwoFactorEnabled;
    [ObservableProperty] private bool _cloudTwoFactorEnvConfigured;
    [ObservableProperty] private int _cloudTwoFactorTrustDays = 7;
    private string _cloudTwoFactorTrustDaysText = "7";
    private bool _syncingTwoFactorTrustText;
    public string CloudTwoFactorTrustDaysText
    {
        get => _cloudTwoFactorTrustDaysText;
        set
        {
            string incoming = value ?? string.Empty;
            string digits = SanitizeUnsignedIntDigits(incoming, 2);
            if (!string.Equals(_cloudTwoFactorTrustDaysText, digits, StringComparison.Ordinal) ||
                !string.Equals(incoming, digits, StringComparison.Ordinal))
            {
                _cloudTwoFactorTrustDaysText = digits;
                OnPropertyChanged(nameof(CloudTwoFactorTrustDaysText));
            }
            if (int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) &&
                parsed >= 0 && parsed <= 30 && CloudTwoFactorTrustDays != parsed)
            {
                _syncingTwoFactorTrustText = true;
                try { CloudTwoFactorTrustDays = parsed; }
                finally { _syncingTwoFactorTrustText = false; }
            }
        }
    }
    partial void OnCloudTwoFactorTrustDaysChanged(int value)
    {
        if (_syncingTwoFactorTrustText) return;
        SyncNumericText(ref _cloudTwoFactorTrustDaysText, Math.Clamp(value, 0, 30).ToString(CultureInfo.InvariantCulture), nameof(CloudTwoFactorTrustDaysText));
    }
    public void CommitCloudTwoFactorTrustDaysText()
    {
        int next = int.TryParse(_cloudTwoFactorTrustDaysText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed)
            ? Math.Clamp(parsed, 0, 30)
            : Math.Clamp(CloudTwoFactorTrustDays, 0, 30);
        CloudTwoFactorTrustDays = next;
        SyncNumericText(ref _cloudTwoFactorTrustDaysText, next.ToString(CultureInfo.InvariantCulture), nameof(CloudTwoFactorTrustDaysText));
    }
    [ObservableProperty] private string _cloudTwoFactorTrustExpiresText = "—";
    [ObservableProperty] private bool _isTwoFactorSetupInProgress;
    [ObservableProperty] private string _twoFactorSetupToken = string.Empty;
    [ObservableProperty] private string _twoFactorSetupSecret = string.Empty;
    [ObservableProperty] private string _twoFactorSetupOtpauthUrl = string.Empty;
    [ObservableProperty] private string _twoFactorCodeInput = string.Empty;
    [ObservableProperty] private string _twoFactorDisableEmergencyInput = string.Empty;

    [ObservableProperty] private bool _cloudStaticPasscodeEnabled;
    [ObservableProperty] private int _cloudStaticPasscodeTrustDays = 7;
    private string _cloudStaticPasscodeTrustDaysText = "7";
    private bool _syncingStaticPasscodeTrustText;
    public string CloudStaticPasscodeTrustDaysText
    {
        get => _cloudStaticPasscodeTrustDaysText;
        set
        {
            string incoming = value ?? string.Empty;
            string digits = SanitizeUnsignedIntDigits(incoming, 2);
            if (!string.Equals(_cloudStaticPasscodeTrustDaysText, digits, StringComparison.Ordinal) ||
                !string.Equals(incoming, digits, StringComparison.Ordinal))
            {
                _cloudStaticPasscodeTrustDaysText = digits;
                OnPropertyChanged(nameof(CloudStaticPasscodeTrustDaysText));
            }
            if (int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) &&
                parsed >= 0 && parsed <= 30 && CloudStaticPasscodeTrustDays != parsed)
            {
                _syncingStaticPasscodeTrustText = true;
                try { CloudStaticPasscodeTrustDays = parsed; }
                finally { _syncingStaticPasscodeTrustText = false; }
            }
        }
    }
    partial void OnCloudStaticPasscodeTrustDaysChanged(int value)
    {
        if (_syncingStaticPasscodeTrustText) return;
        SyncNumericText(ref _cloudStaticPasscodeTrustDaysText, Math.Clamp(value, 0, 30).ToString(CultureInfo.InvariantCulture), nameof(CloudStaticPasscodeTrustDaysText));
    }
    public void CommitCloudStaticPasscodeTrustDaysText()
    {
        int next = int.TryParse(_cloudStaticPasscodeTrustDaysText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed)
            ? Math.Clamp(parsed, 0, 30)
            : Math.Clamp(CloudStaticPasscodeTrustDays, 0, 30);
        CloudStaticPasscodeTrustDays = next;
        SyncNumericText(ref _cloudStaticPasscodeTrustDaysText, next.ToString(CultureInfo.InvariantCulture), nameof(CloudStaticPasscodeTrustDaysText));
    }
    [ObservableProperty] private string _cloudStaticPasscodeTrustExpiresText = "—";
    [ObservableProperty] private string _staticPassphraseInput = string.Empty;
    [ObservableProperty] private string _staticPassphraseConfirmInput = string.Empty;
    [ObservableProperty] private string _staticPassphraseCurrentInput = string.Empty;
    [ObservableProperty] private string _staticPassphraseDisableInput = string.Empty;
    [ObservableProperty] private string _staticPassphraseDisableEmergencyInput = string.Empty;

    [ObservableProperty] private bool _cloudEmergencyTokensEnabled;
    [ObservableProperty] private bool _cloudEmergencyTokensKeyAvailable = true;
    [ObservableProperty] private int _cloudEmergencyTokensRemaining;
    [ObservableProperty] private int _cloudEmergencyTokensTotal;
    [ObservableProperty] private string _emergencyResetPassphraseInput = string.Empty;
    [ObservableProperty] private string _emergencyResetTotpInput = string.Empty;
    [ObservableProperty] private bool _isTwoFactorDisableFormOpen;
    [ObservableProperty] private bool _isStaticPasscodeEnableFormOpen;
    [ObservableProperty] private bool _isStaticPasscodeChangeFormOpen;
    [ObservableProperty] private bool _isStaticPasscodeDisableFormOpen;
    [ObservableProperty] private bool _isEmergencyResetFormOpen;

    public ObservableCollection<string> FreshEmergencyBackupTokens { get; } = new();
    public bool HasFreshEmergencyBackupTokens => FreshEmergencyBackupTokens.Count > 0;
    public string CloudEmergencyTokensSummaryText => CloudEmergencyTokensEnabled
        ? (CloudEmergencyTokensKeyAvailable
            ? $"已启用（剩余 {CloudEmergencyTokensRemaining} / {CloudEmergencyTokensTotal} 枚可用）"
            : "已生成备用令牌，但云端缺少 COOKIE_MASTER_KEY 无法校验")
        : "尚未生成紧急备用令牌（可随时生成 10 枚一次性应急口令）";
    public string CloudTwoFactorBadgeText => CloudTwoFactorEnabled ? "已启用" : "未启用";
    public string CloudStaticPasscodeBadgeText => CloudStaticPasscodeEnabled ? "已启用" : "未启用";
    public string CloudEmergencyTokensBadgeText => CloudEmergencyTokensEnabled
        ? (CloudEmergencyTokensRemaining > 0 ? $"剩余 {CloudEmergencyTokensRemaining}/{CloudEmergencyTokensTotal}" : "已用完")
        : "未启用";

    // Mutual exclusion & state-consistent visibility guards (1:1 Web CloudTwoFactorSettings / CloudStaticPasscodeSettings / CloudEmergencyTokensSettings)
    public bool CanShowTwoFactorSetupCard => !CloudTwoFactorEnabled && IsTwoFactorSetupInProgress;
    public bool CanStartTwoFactorSetup => !CloudTwoFactorEnabled && !CloudStaticPasscodeEnabled && !IsTwoFactorSetupInProgress && !IsCloudSecurityLoading;
    public bool CanShowStaticPasscodeEnableCard => !CloudStaticPasscodeEnabled && !CloudTwoFactorEnabled && !IsTwoFactorSetupInProgress && IsStaticPasscodeEnableFormOpen;
    public bool CanOpenStaticPasscodeEnable => !CloudStaticPasscodeEnabled && !CloudTwoFactorEnabled && !IsTwoFactorSetupInProgress && !IsCloudSecurityLoading;
    public bool CanShowEmergencyResetCard => CloudEmergencyTokensEnabled && IsEmergencyResetFormOpen;

    private void NotifySecurityFormGuards()
    {
        OnPropertyChanged(nameof(CanShowTwoFactorSetupCard));
        OnPropertyChanged(nameof(CanStartTwoFactorSetup));
        OnPropertyChanged(nameof(CanShowStaticPasscodeEnableCard));
        OnPropertyChanged(nameof(CanOpenStaticPasscodeEnable));
        OnPropertyChanged(nameof(CanShowEmergencyResetCard));
    }

    partial void OnIsCloudSecurityLoadingChanged(bool value) => NotifySecurityFormGuards();
    partial void OnIsTwoFactorSetupInProgressChanged(bool value) => NotifySecurityFormGuards();
    partial void OnIsStaticPasscodeEnableFormOpenChanged(bool value) => NotifySecurityFormGuards();
    partial void OnIsEmergencyResetFormOpenChanged(bool value) => NotifySecurityFormGuards();

    partial void OnCloudTwoFactorEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(CloudTwoFactorBadgeText));
        NotifySecurityFormGuards();
    }
    partial void OnCloudStaticPasscodeEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(CloudStaticPasscodeBadgeText));
        NotifySecurityFormGuards();
    }
    partial void OnCloudEmergencyTokensEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(CloudEmergencyTokensSummaryText));
        OnPropertyChanged(nameof(CloudEmergencyTokensBadgeText));
        NotifySecurityFormGuards();
    }
    partial void OnCloudEmergencyTokensKeyAvailableChanged(bool value) => OnPropertyChanged(nameof(CloudEmergencyTokensSummaryText));
    partial void OnCloudEmergencyTokensRemainingChanged(int value)
    {
        OnPropertyChanged(nameof(CloudEmergencyTokensSummaryText));
        OnPropertyChanged(nameof(CloudEmergencyTokensBadgeText));
    }
    partial void OnCloudEmergencyTokensTotalChanged(int value)
    {
        OnPropertyChanged(nameof(CloudEmergencyTokensSummaryText));
        OnPropertyChanged(nameof(CloudEmergencyTokensBadgeText));
    }

    public void ClearSensitiveSecurityState()
    {
        IsTwoFactorSetupInProgress = false;
        IsTwoFactorDisableFormOpen = false;
        IsStaticPasscodeEnableFormOpen = false;
        IsStaticPasscodeChangeFormOpen = false;
        IsStaticPasscodeDisableFormOpen = false;
        IsEmergencyResetFormOpen = false;
        TwoFactorSetupToken = string.Empty;
        TwoFactorSetupSecret = string.Empty;
        TwoFactorSetupOtpauthUrl = string.Empty;
        TwoFactorCodeInput = string.Empty;
        TwoFactorDisableEmergencyInput = string.Empty;
        StaticPassphraseInput = string.Empty;
        StaticPassphraseConfirmInput = string.Empty;
        StaticPassphraseCurrentInput = string.Empty;
        StaticPassphraseDisableInput = string.Empty;
        StaticPassphraseDisableEmergencyInput = string.Empty;
        EmergencyResetPassphraseInput = string.Empty;
        EmergencyResetTotpInput = string.Empty;
        MysqlPasswordInput = string.Empty;
        B2SecretAccessKeyInput = string.Empty;
        YouTubeApiKeyInput = string.Empty;
        if (FreshEmergencyBackupTokens.Count > 0)
        {
            FreshEmergencyBackupTokens.Clear();
            OnPropertyChanged(nameof(HasFreshEmergencyBackupTokens));
        }
    }

    [RelayCommand]
    public void CancelCloudTwoFactorSetup()
    {
        IsTwoFactorSetupInProgress = false;
        TwoFactorSetupToken = string.Empty;
        TwoFactorSetupSecret = string.Empty;
        TwoFactorSetupOtpauthUrl = string.Empty;
        TwoFactorCodeInput = string.Empty;
    }

    [RelayCommand]
    public void ToggleTwoFactorDisableForm()
    {
        TwoFactorCodeInput = string.Empty;
        TwoFactorDisableEmergencyInput = string.Empty;
        IsTwoFactorDisableFormOpen = CloudTwoFactorEnabled && !IsTwoFactorDisableFormOpen;
    }

    [RelayCommand]
    public void ToggleStaticPasscodeEnableForm()
    {
        StaticPassphraseInput = string.Empty;
        StaticPassphraseConfirmInput = string.Empty;
        bool open = !CloudStaticPasscodeEnabled && !CloudTwoFactorEnabled && !IsStaticPasscodeEnableFormOpen;
        if (open && IsTwoFactorSetupInProgress)
        {
            CancelCloudTwoFactorSetup();
        }
        IsStaticPasscodeEnableFormOpen = open;
    }

    [RelayCommand]
    public void ToggleStaticPasscodeChangeForm()
    {
        StaticPassphraseCurrentInput = string.Empty;
        StaticPassphraseInput = string.Empty;
        StaticPassphraseConfirmInput = string.Empty;
        StaticPassphraseDisableInput = string.Empty;
        StaticPassphraseDisableEmergencyInput = string.Empty;
        bool open = CloudStaticPasscodeEnabled && !IsStaticPasscodeChangeFormOpen;
        IsStaticPasscodeChangeFormOpen = open;
        if (open) IsStaticPasscodeDisableFormOpen = false;
    }

    [RelayCommand]
    public void ToggleStaticPasscodeDisableForm()
    {
        StaticPassphraseCurrentInput = string.Empty;
        StaticPassphraseInput = string.Empty;
        StaticPassphraseConfirmInput = string.Empty;
        StaticPassphraseDisableInput = string.Empty;
        StaticPassphraseDisableEmergencyInput = string.Empty;
        bool open = CloudStaticPasscodeEnabled && !IsStaticPasscodeDisableFormOpen;
        IsStaticPasscodeDisableFormOpen = open;
        if (open) IsStaticPasscodeChangeFormOpen = false;
    }

    [RelayCommand]
    public void ToggleEmergencyResetForm()
    {
        EmergencyResetPassphraseInput = string.Empty;
        EmergencyResetTotpInput = string.Empty;
        IsEmergencyResetFormOpen = CloudEmergencyTokensEnabled && !IsEmergencyResetFormOpen;
    }

    [RelayCommand]
    public void HideFreshEmergencyTokens()
    {
        if (FreshEmergencyBackupTokens.Count > 0)
        {
            FreshEmergencyBackupTokens.Clear();
            OnPropertyChanged(nameof(HasFreshEmergencyBackupTokens));
        }
    }

    private void ReconcileSecurityFormsWithRemoteState()
    {
        if (CloudTwoFactorEnabled)
        {
            if (IsTwoFactorSetupInProgress)
            {
                IsTwoFactorSetupInProgress = false;
                TwoFactorSetupToken = string.Empty;
                TwoFactorSetupSecret = string.Empty;
                TwoFactorSetupOtpauthUrl = string.Empty;
                TwoFactorCodeInput = string.Empty;
            }
            if (IsStaticPasscodeEnableFormOpen)
            {
                IsStaticPasscodeEnableFormOpen = false;
                StaticPassphraseInput = string.Empty;
                StaticPassphraseConfirmInput = string.Empty;
            }
        }
        else if (IsTwoFactorDisableFormOpen)
        {
            IsTwoFactorDisableFormOpen = false;
            TwoFactorCodeInput = string.Empty;
            TwoFactorDisableEmergencyInput = string.Empty;
        }

        if (CloudStaticPasscodeEnabled)
        {
            if (IsStaticPasscodeEnableFormOpen)
            {
                IsStaticPasscodeEnableFormOpen = false;
                StaticPassphraseInput = string.Empty;
                StaticPassphraseConfirmInput = string.Empty;
            }
            if (IsTwoFactorSetupInProgress)
            {
                IsTwoFactorSetupInProgress = false;
                TwoFactorSetupToken = string.Empty;
                TwoFactorSetupSecret = string.Empty;
                TwoFactorSetupOtpauthUrl = string.Empty;
                TwoFactorCodeInput = string.Empty;
            }
        }
        else
        {
            if (IsStaticPasscodeChangeFormOpen || IsStaticPasscodeDisableFormOpen)
            {
                IsStaticPasscodeChangeFormOpen = false;
                IsStaticPasscodeDisableFormOpen = false;
                StaticPassphraseCurrentInput = string.Empty;
                StaticPassphraseInput = string.Empty;
                StaticPassphraseConfirmInput = string.Empty;
                StaticPassphraseDisableInput = string.Empty;
                StaticPassphraseDisableEmergencyInput = string.Empty;
            }
        }

        if (!CloudEmergencyTokensEnabled && IsEmergencyResetFormOpen)
        {
            IsEmergencyResetFormOpen = false;
            EmergencyResetPassphraseInput = string.Empty;
            EmergencyResetTotpInput = string.Empty;
        }
    }

    private async Task LoadCloudSecurityStatusCoreAsync()
    {
        CancellationToken ct = SnapshotLifeToken();
        var t1 = _cloud.FetchCloudTwoFactorStatusAsync(_config, ct);
        var t2 = _cloud.FetchCloudStaticPasscodeStatusAsync(_config, ct);
        var t3 = _cloud.FetchCloudEmergencyTokensStatusAsync(_config, ct);
        await Task.WhenAll(t1, t2, t3);

        var tf = t1.Result;
        CloudTwoFactorEnabled = tf.Enabled;
        CloudTwoFactorEnvConfigured = tf.EnvTotpConfigured;
        CloudTwoFactorTrustDays = Math.Clamp(tf.DefaultTrustSeconds / 86400, 0, 30);
        SyncNumericText(ref _cloudTwoFactorTrustDaysText, CloudTwoFactorTrustDays.ToString(CultureInfo.InvariantCulture), nameof(CloudTwoFactorTrustDaysText));
        CloudTwoFactorTrustExpiresText = string.IsNullOrWhiteSpace(tf.TrustExpiresAt) ? "—" : FeedEntryItem.FormatShortTime(tf.TrustExpiresAt);

        var sp = t2.Result;
        CloudStaticPasscodeEnabled = sp.Enabled;
        CloudStaticPasscodeTrustDays = Math.Clamp(sp.DefaultTrustSeconds / 86400, 0, 30);
        SyncNumericText(ref _cloudStaticPasscodeTrustDaysText, CloudStaticPasscodeTrustDays.ToString(CultureInfo.InvariantCulture), nameof(CloudStaticPasscodeTrustDaysText));
        CloudStaticPasscodeTrustExpiresText = string.IsNullOrWhiteSpace(sp.TrustExpiresAt) ? "—" : FeedEntryItem.FormatShortTime(sp.TrustExpiresAt);

        var et = t3.Result;
        CloudEmergencyTokensEnabled = et.Enabled;
        CloudEmergencyTokensKeyAvailable = et.KeyAvailable;
        CloudEmergencyTokensRemaining = et.RemainingCount;
        CloudEmergencyTokensTotal = et.TotalCount;

        ReconcileSecurityFormsWithRemoteState();
    }

    [RelayCommand]
    public async Task LoadCloudSecurityStatusAsync()
    {
        if (!_config.IsConfigured || !IsCloudAuthenticated || IsCloudSecurityLoading) return;
        IsCloudSecurityLoading = true;
        CloudSecurityStatusMessage = string.Empty;
        try
        {
            await LoadCloudSecurityStatusCoreAsync();
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { CloudSecurityStatusMessage = $"加载安全配置失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudSecurityLoading = false; }
    }

    [RelayCommand]
    public async Task StartCloudTwoFactorSetupAsync()
    {
        if (!_config.IsConfigured || !IsCloudAuthenticated || IsCloudSecurityLoading || CloudTwoFactorEnabled || CloudStaticPasscodeEnabled) return;
        IsStaticPasscodeEnableFormOpen = false;
        StaticPassphraseInput = string.Empty;
        StaticPassphraseConfirmInput = string.Empty;
        IsCloudSecurityLoading = true;
        try
        {
            var setup = await _cloud.StartCloudTwoFactorSetupAsync(_config, SnapshotLifeToken());
            TwoFactorSetupToken = setup.SetupToken;
            TwoFactorSetupSecret = setup.Secret;
            TwoFactorSetupOtpauthUrl = setup.OtpauthUrl;
            TwoFactorCodeInput = string.Empty;
            IsTwoFactorSetupInProgress = true;
            CloudSecurityStatusMessage = "请在验证器 App 中录入上方密钥后，输入 6 位动态验证码完成绑定。";
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { CloudSecurityStatusMessage = $"初始化 2FA 失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudSecurityLoading = false; }
    }

    [RelayCommand]
    public async Task ConfirmEnableCloudTwoFactorAsync()
    {
        if (IsCloudSecurityLoading) return;
        if (string.IsNullOrWhiteSpace(TwoFactorSetupToken) || string.IsNullOrWhiteSpace(TwoFactorCodeInput))
        {
            CloudSecurityStatusMessage = "请填写 6 位动态验证码。";
            return;
        }
        IsCloudSecurityLoading = true;
        try
        {
            CommitCloudTwoFactorTrustDaysText();
            int secs = Math.Clamp(CloudTwoFactorTrustDays, 0, 30) * 86400;
            await _cloud.EnableCloudTwoFactorAsync(_config, TwoFactorSetupToken, TwoFactorCodeInput, secs, SnapshotLifeToken());
            IsTwoFactorSetupInProgress = false;
            TwoFactorSetupToken = string.Empty;
            TwoFactorSetupSecret = string.Empty;
            TwoFactorSetupOtpauthUrl = string.Empty;
            TwoFactorCodeInput = string.Empty;
            CloudSecurityStatusMessage = "双因素验证（2FA）已开启。";
            await LoadCloudSecurityStatusCoreAsync();
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { CloudSecurityStatusMessage = $"开启 2FA 失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudSecurityLoading = false; }
    }

    [RelayCommand]
    public async Task SaveCloudTwoFactorTrustAsync()
    {
        if (IsCloudSecurityLoading) return;
        IsCloudSecurityLoading = true;
        try
        {
            CommitCloudTwoFactorTrustDaysText();
            int secs = Math.Clamp(CloudTwoFactorTrustDays, 0, 30) * 86400;
            await _cloud.SaveCloudTwoFactorSettingsAsync(_config, secs, applyToCurrentBrowser: true, SnapshotLifeToken());
            CloudSecurityStatusMessage = "2FA 信任期限已保存。";
            await LoadCloudSecurityStatusCoreAsync();
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { CloudSecurityStatusMessage = $"保存失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudSecurityLoading = false; }
    }

    [RelayCommand]
    public async Task DisableCloudTwoFactorAsync()
    {
        if (IsCloudSecurityLoading) return;
        if (string.IsNullOrWhiteSpace(TwoFactorCodeInput) && string.IsNullOrWhiteSpace(TwoFactorDisableEmergencyInput))
        {
            CloudSecurityStatusMessage = "关闭 2FA 需输入当前 6 位验证码或一枚紧急备用令牌。";
            return;
        }
        IsCloudSecurityLoading = true;
        try
        {
            await _cloud.DisableCloudTwoFactorAsync(_config, TwoFactorCodeInput, TwoFactorDisableEmergencyInput, SnapshotLifeToken());
            TwoFactorCodeInput = string.Empty;
            TwoFactorDisableEmergencyInput = string.Empty;
            IsTwoFactorDisableFormOpen = false;
            CloudSecurityStatusMessage = "双因素验证（2FA）已关闭。";
            await LoadCloudSecurityStatusCoreAsync();
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { CloudSecurityStatusMessage = $"关闭 2FA 失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudSecurityLoading = false; }
    }

    [RelayCommand]
    public async Task RevokeAllCloudTwoFactorTrustAsync()
    {
        if (IsCloudSecurityLoading) return;
        IsCloudSecurityLoading = true;
        try
        {
            await _cloud.RevokeAllCloudTwoFactorTrustAsync(_config, SnapshotLifeToken());
            CloudSecurityStatusMessage = "已撤销所有设备的 2FA 信任记录。";
            await LoadCloudSecurityStatusCoreAsync();
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { CloudSecurityStatusMessage = $"操作失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudSecurityLoading = false; }
    }

    [RelayCommand]
    public async Task EnableCloudStaticPasscodeAsync()
    {
        if (IsCloudSecurityLoading || CloudTwoFactorEnabled) return;
        if (string.IsNullOrWhiteSpace(StaticPassphraseInput) || StaticPassphraseInput != StaticPassphraseConfirmInput)
        {
            CloudSecurityStatusMessage = "请填写两次一致的静态访问口令。";
            return;
        }
        IsCloudSecurityLoading = true;
        try
        {
            CommitCloudStaticPasscodeTrustDaysText();
            int secs = Math.Clamp(CloudStaticPasscodeTrustDays, 0, 30) * 86400;
            await _cloud.EnableCloudStaticPasscodeAsync(_config, StaticPassphraseInput, StaticPassphraseConfirmInput, secs, SnapshotLifeToken());
            StaticPassphraseInput = string.Empty;
            StaticPassphraseConfirmInput = string.Empty;
            IsStaticPasscodeEnableFormOpen = false;
            CloudSecurityStatusMessage = "静态访问口令已启用。";
            await LoadCloudSecurityStatusCoreAsync();
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { CloudSecurityStatusMessage = $"启用失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudSecurityLoading = false; }
    }

    [RelayCommand]
    public async Task ChangeCloudStaticPasscodeAsync()
    {
        if (IsCloudSecurityLoading) return;
        if (string.IsNullOrWhiteSpace(StaticPassphraseCurrentInput) ||
            string.IsNullOrWhiteSpace(StaticPassphraseInput) ||
            StaticPassphraseInput != StaticPassphraseConfirmInput)
        {
            CloudSecurityStatusMessage = "请填写当前口令及两次一致的新口令。";
            return;
        }
        IsCloudSecurityLoading = true;
        try
        {
            await _cloud.ChangeCloudStaticPasscodeAsync(_config, StaticPassphraseCurrentInput, StaticPassphraseInput, StaticPassphraseConfirmInput, SnapshotLifeToken());
            StaticPassphraseCurrentInput = string.Empty;
            StaticPassphraseInput = string.Empty;
            StaticPassphraseConfirmInput = string.Empty;
            IsStaticPasscodeChangeFormOpen = false;
            CloudSecurityStatusMessage = "静态访问口令已更新。";
            await LoadCloudSecurityStatusCoreAsync();
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { CloudSecurityStatusMessage = $"修改失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudSecurityLoading = false; }
    }

    [RelayCommand]
    public async Task SaveCloudStaticPasscodeTrustAsync()
    {
        if (IsCloudSecurityLoading) return;
        IsCloudSecurityLoading = true;
        try
        {
            CommitCloudStaticPasscodeTrustDaysText();
            int secs = Math.Clamp(CloudStaticPasscodeTrustDays, 0, 30) * 86400;
            await _cloud.SaveCloudStaticPasscodeSettingsAsync(_config, secs, applyToCurrentBrowser: true, SnapshotLifeToken());
            CloudSecurityStatusMessage = "静态口令信任期限已保存。";
            await LoadCloudSecurityStatusCoreAsync();
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { CloudSecurityStatusMessage = $"保存信任期限失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudSecurityLoading = false; }
    }

    [RelayCommand]
    public async Task DisableCloudStaticPasscodeAsync()
    {
        if (IsCloudSecurityLoading) return;
        if (string.IsNullOrWhiteSpace(StaticPassphraseDisableInput) &&
            string.IsNullOrWhiteSpace(StaticPassphraseDisableEmergencyInput))
        {
            CloudSecurityStatusMessage = "请输入当前静态口令或一枚紧急备用令牌以关闭保护。";
            return;
        }
        IsCloudSecurityLoading = true;
        try
        {
            await _cloud.DisableCloudStaticPasscodeAsync(_config, StaticPassphraseDisableInput, StaticPassphraseDisableEmergencyInput, SnapshotLifeToken());
            StaticPassphraseDisableInput = string.Empty;
            StaticPassphraseDisableEmergencyInput = string.Empty;
            IsStaticPasscodeDisableFormOpen = false;
            CloudSecurityStatusMessage = "静态访问口令已关闭。";
            await LoadCloudSecurityStatusCoreAsync();
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { CloudSecurityStatusMessage = $"关闭失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudSecurityLoading = false; }
    }

    [RelayCommand]
    public async Task RevokeAllCloudStaticPasscodeTrustAsync()
    {
        if (IsCloudSecurityLoading) return;
        IsCloudSecurityLoading = true;
        try
        {
            await _cloud.RevokeAllCloudStaticPasscodeTrustAsync(_config, SnapshotLifeToken());
            CloudSecurityStatusMessage = "已撤销所有设备的静态口令信任记录。";
            await LoadCloudSecurityStatusCoreAsync();
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { CloudSecurityStatusMessage = $"操作失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudSecurityLoading = false; }
    }

    [RelayCommand]
    public async Task GenerateCloudEmergencyTokensAsync()
    {
        if (IsCloudSecurityLoading) return;
        IsCloudSecurityLoading = true;
        try
        {
            var res = await _cloud.GenerateCloudEmergencyTokensAsync(_config, SnapshotLifeToken());
            FreshEmergencyBackupTokens.Clear();
            foreach (string t in res.Tokens) FreshEmergencyBackupTokens.Add(t);
            OnPropertyChanged(nameof(HasFreshEmergencyBackupTokens));
            CloudEmergencyTokensEnabled = res.Enabled || FreshEmergencyBackupTokens.Count > 0;
            CloudEmergencyTokensRemaining = res.RemainingCount;
            CloudEmergencyTokensTotal = res.TotalCount;
            CloudSecurityStatusMessage = "已生成一次性紧急备用令牌，请立即妥善保存（切离此页后明文自动销毁）。";
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { CloudSecurityStatusMessage = $"生成失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudSecurityLoading = false; }
    }

    [RelayCommand]
    public async Task ResetCloudEmergencyTokensAsync()
    {
        if (IsCloudSecurityLoading) return;
        IsCloudSecurityLoading = true;
        try
        {
            var res = await _cloud.ResetCloudEmergencyTokensAsync(_config, EmergencyResetPassphraseInput, EmergencyResetTotpInput, SnapshotLifeToken());
            EmergencyResetPassphraseInput = string.Empty;
            EmergencyResetTotpInput = string.Empty;
            IsEmergencyResetFormOpen = false;
            FreshEmergencyBackupTokens.Clear();
            foreach (string t in res.Tokens) FreshEmergencyBackupTokens.Add(t);
            OnPropertyChanged(nameof(HasFreshEmergencyBackupTokens));
            CloudEmergencyTokensEnabled = res.Enabled || FreshEmergencyBackupTokens.Count > 0;
            CloudEmergencyTokensRemaining = res.RemainingCount;
            CloudEmergencyTokensTotal = res.TotalCount;
            CloudSecurityStatusMessage = "紧急备用令牌已重新生成，旧令牌全部作废。";
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { CloudSecurityStatusMessage = $"重置失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudSecurityLoading = false; }
    }

    // Tab 3: Desktop Migration & Cloud Export
    public ObservableCollection<CloudMigrationCategoryRow> CloudMigrationCategories { get; } = new();
    [ObservableProperty] private bool _isCloudMigrationLoading;
    [ObservableProperty] private bool _cloudLegacyDbBound = true;
    [ObservableProperty] private double _cloudLegacyDbPercent;
    [ObservableProperty] private string _cloudLegacyDbUsageText = "0 B / 500 MB";
    [ObservableProperty] private string _cloudMigrationDeviceSummary = "尚未扫描桌面数据";
    [ObservableProperty] private string _cloudMigrationJobSummary = "暂无进行中的迁移任务";
    [ObservableProperty] private string _cloudMigrationDeviceId = string.Empty;
    [ObservableProperty] private string _cloudMigrationAccountPrefix = string.Empty;
    [ObservableProperty] private int _cloudMigrationConcurrency = 2;
    private string _cloudMigrationConcurrencyText = "2";
    private bool _syncingMigrationConcurrencyText;
    public string CloudMigrationConcurrencyText
    {
        get => _cloudMigrationConcurrencyText;
        set
        {
            string incoming = value ?? string.Empty;
            string digits = SanitizeUnsignedIntDigits(incoming, 2);
            if (!string.Equals(_cloudMigrationConcurrencyText, digits, StringComparison.Ordinal) ||
                !string.Equals(incoming, digits, StringComparison.Ordinal))
            {
                _cloudMigrationConcurrencyText = digits;
                OnPropertyChanged(nameof(CloudMigrationConcurrencyText));
            }
            if (int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) &&
                parsed >= 1 && parsed <= 8 && CloudMigrationConcurrency != parsed)
            {
                _syncingMigrationConcurrencyText = true;
                try { CloudMigrationConcurrency = parsed; }
                finally { _syncingMigrationConcurrencyText = false; }
            }
        }
    }
    partial void OnCloudMigrationConcurrencyChanged(int value)
    {
        if (_syncingMigrationConcurrencyText) return;
        SyncNumericText(ref _cloudMigrationConcurrencyText, Math.Clamp(value, 1, 8).ToString(CultureInfo.InvariantCulture), nameof(CloudMigrationConcurrencyText));
    }
    public void CommitCloudMigrationConcurrencyText()
    {
        int next = int.TryParse(_cloudMigrationConcurrencyText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed)
            ? Math.Clamp(parsed, 1, 8)
            : Math.Clamp(CloudMigrationConcurrency, 1, 8);
        CloudMigrationConcurrency = next;
        SyncNumericText(ref _cloudMigrationConcurrencyText, next.ToString(CultureInfo.InvariantCulture), nameof(CloudMigrationConcurrencyText));
    }
    [ObservableProperty] private string _cloudExportSummaryText = "点击「获取导出摘要」统计可导出记录";

    [RelayCommand]
    public async Task LoadCloudMigrationStateAsync()
    {
        if (!_config.IsConfigured || !IsCloudAuthenticated) return;
        IsCloudMigrationLoading = true;
        try
        {
            var st = await _cloud.FetchCloudMigrationStateAsync(_config, SnapshotLifeToken());
            CloudLegacyDbBound = st.LegacyDbBound;
            CloudLegacyDbPercent = Math.Clamp(st.LegacyDbPercent, 0, 100);
            CloudLegacyDbUsageText = $"{CloudDbQuotaItem.FormatBytes(st.LegacyDbBytes)} / {CloudDbQuotaItem.FormatBytes(st.LegacyDbLimitBytes)} ({CloudLegacyDbPercent:F1}%)";
            CloudMigrationConcurrency = Math.Clamp(st.Concurrency, 1, 8);
            SyncNumericText(ref _cloudMigrationConcurrencyText, CloudMigrationConcurrency.ToString(CultureInfo.InvariantCulture), nameof(CloudMigrationConcurrencyText));
            CloudMigrationDeviceId = st.SelectedDeviceId;
            CloudMigrationAccountPrefix = st.SelectedAccountPrefix;
            CloudMigrationDeviceSummary = st.OnlineDeviceCount > 0
                ? $"在线 VRCXD 伴侣：{st.OnlineDeviceCount} 台" + (string.IsNullOrEmpty(st.ScannedAt) ? "" : $" · 最近扫描 {FeedEntryItem.FormatShortTime(st.ScannedAt)}")
                : "当前无在线 VRCXD 伴侣（请保持 Windows 伴侣在线以扫描/迁移本地 VRCX.sqlite3）";
            CloudMigrationJobSummary = st.JobSummary;
            CloudMigrationCategories.Clear();
            foreach (var row in st.Categories) CloudMigrationCategories.Add(row);
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { CloudMigrationJobSummary = $"拉取迁移状态失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudMigrationLoading = false; }
    }

    [RelayCommand]
    public async Task ScanCloudMigrationAsync()
    {
        if (!_config.IsConfigured || !IsCloudAuthenticated) return;
        IsCloudMigrationLoading = true;
        try
        {
            await _cloud.RequestCloudMigrationScanAsync(_config, CloudMigrationDeviceId, SnapshotLifeToken());
            GlobalStatusMessage = "已向在线 VRCXD 伴侣下发本地数据库扫描指令";
            await LoadCloudMigrationStateAsync();
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { IsCloudMigrationLoading = false; }
    }

    [RelayCommand]
    public async Task StartCloudMigrationAsync() => await RunCloudMigrationCoreAsync(repairMismatched: false);

    [RelayCommand]
    public async Task RepairCloudMigrationAsync() => await RunCloudMigrationCoreAsync(repairMismatched: true);

    private async Task RunCloudMigrationCoreAsync(bool repairMismatched)
    {
        if (!_config.IsConfigured || !IsCloudAuthenticated) return;
        IsCloudMigrationLoading = true;
        try
        {
            CommitCloudMigrationConcurrencyText();
            var keys = CloudMigrationCategories.Count > 0
                ? CloudMigrationCategories.Select(c => c.Key).ToList()
                : CloudWorkerClient.OfficialMigrationCategories.Select(c => c.Key).ToList();
            await _cloud.StartCloudMigrationAsync(_config, CloudMigrationDeviceId, CloudMigrationAccountPrefix, keys, CloudMigrationConcurrency, repairMismatched, SnapshotLifeToken());
            GlobalStatusMessage = repairMismatched ? "已启动缺漏补齐迁移任务" : "已启动桌面历史数据迁移任务";
            await LoadCloudMigrationStateAsync();
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { IsCloudMigrationLoading = false; }
    }

    [RelayCommand]
    public async Task CancelCloudMigrationAsync()
    {
        if (!_config.IsConfigured || !IsCloudAuthenticated) return;
        IsCloudMigrationLoading = true;
        try
        {
            await _cloud.CancelCloudMigrationAsync(_config, SnapshotLifeToken());
            GlobalStatusMessage = "已请求取消云端迁移任务";
            await LoadCloudMigrationStateAsync();
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { IsCloudMigrationLoading = false; }
    }

    [RelayCommand]
    public async Task FetchCloudExportSummaryAsync()
    {
        if (!_config.IsConfigured || !IsCloudAuthenticated) return;
        IsCloudMigrationLoading = true;
        try
        {
            JToken? res = await _cloud.FetchCloudExportSummaryAsync(_config, SnapshotLifeToken());
            if (res is JObject obj)
            {
                long activeRows = obj.Value<long?>("totalActiveRows") ?? 0;
                long legacyRows = obj.Value<long?>("totalLegacyRows") ?? 0;
                long total = activeRows + legacyRows;
                if (total == 0)
                {
                    total = obj.Value<long?>("totalRows") ?? obj["summary"]?.Value<long?>("totalRows") ?? 0;
                }
                int tables = (obj["tables"] as JArray)?.Count
                    ?? (obj["tables"] as JObject)?.Count
                    ?? (obj["counts"] as JObject)?.Count
                    ?? 0;
                CloudExportSummaryText = tables > 0 || total > 0
                    ? $"云端可导出总计 {total:N0} 条记录（活跃 {activeRows:N0} + 历史归档 {legacyRows:N0}，覆盖 {Math.Max(tables, 1)} 张表）"
                    : "云端暂无可导出的历史数据记录";
            }
            else
            {
                CloudExportSummaryText = "已拉取云端数据摘要";
            }
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { CloudExportSummaryText = $"获取摘要失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudMigrationLoading = false; }
    }

    // Tab 4: Cloud Storage (D1 + External MySQL 5.7+ + R2/B2 + Compaction/Cleanup)
    private bool _isHydratingCloudStorage;
    [ObservableProperty] private bool _isCloudStorageExtraLoading;
    [ObservableProperty] private string _cloudStorageStatusMessage = string.Empty;

    [ObservableProperty] private bool _mysqlEnabled;
    [ObservableProperty] private bool _mysqlSavedEnabled;
    [ObservableProperty] private string _mysqlMode = "new_writes_only";
    [ObservableProperty] private string _mysqlConnectionType = "direct";
    [ObservableProperty] private bool _mysqlHyperdriveBound;
    [ObservableProperty] private string _mysqlHost = string.Empty;
    [ObservableProperty] private int _mysqlPort = 3306;
    private string _mysqlPortText = "3306";
    public string MysqlPortText
    {
        get => _mysqlPortText;
        set
        {
            string incoming = value ?? string.Empty;
            string digits = new string(incoming.Where(char.IsDigit).Take(5).ToArray());
            if (!string.Equals(_mysqlPortText, digits, StringComparison.Ordinal) ||
                !string.Equals(incoming, digits, StringComparison.Ordinal))
            {
                _mysqlPortText = digits;
                OnPropertyChanged(nameof(MysqlPortText));
            }
            if (int.TryParse(digits, out int parsed) && parsed >= 1 && parsed <= 65535 && MysqlPort != parsed)
            {
                MysqlPort = parsed;
            }
        }
    }
    partial void OnMysqlPortChanged(int value)
    {
        int safe = Math.Clamp(value <= 0 ? 3306 : value, 1, 65535);
        string text = safe.ToString(CultureInfo.InvariantCulture);
        if (!string.Equals(_mysqlPortText, text, StringComparison.Ordinal))
        {
            _mysqlPortText = text;
            OnPropertyChanged(nameof(MysqlPortText));
        }
    }
    [ObservableProperty] private string _mysqlDatabase = string.Empty;
    [ObservableProperty] private string _mysqlUsername = string.Empty;
    [ObservableProperty] private string _mysqlPasswordInput = string.Empty;
    [ObservableProperty] private bool _mysqlHasSavedPassword;
    [ObservableProperty] private string _mysqlSslMode = "disabled";
    [ObservableProperty] private string _mysqlTablePrefix = "vrcx_";
    [ObservableProperty] private string _mysqlRuntimeSummary = "未启用外部 MySQL";

    public bool IsMysqlHybridMode => !string.Equals(MysqlMode, "full_migrate", StringComparison.OrdinalIgnoreCase);
    public bool IsMysqlFullMigrateMode => string.Equals(MysqlMode, "full_migrate", StringComparison.OrdinalIgnoreCase);
    public bool IsMysqlPendingDisable => MysqlSavedEnabled && !MysqlEnabled;
    public bool IsMysqlBadgeEnabled => MysqlSavedEnabled && MysqlEnabled;
    public bool IsMysqlUnsavedBadge => (MysqlEnabled && !MysqlSavedEnabled) || IsMysqlPendingDisable;
    public bool IsMysqlLegacySkipVerifyVisible => string.Equals(MysqlSslMode, "skip_verify", StringComparison.OrdinalIgnoreCase);
    public string MysqlStatusBadgeText => IsMysqlPendingDisable
        ? "待停用"
        : MysqlSavedEnabled
            ? (IsMysqlFullMigrateMode ? "全量迁移模式" : "混合兼容模式")
            : (MysqlEnabled ? "待保存" : "未启用");

    partial void OnMysqlEnabledChanged(bool value)
    {
        if (!value) MysqlPasswordInput = string.Empty;
        OnPropertyChanged(nameof(IsMysqlPendingDisable));
        OnPropertyChanged(nameof(IsMysqlBadgeEnabled));
        OnPropertyChanged(nameof(IsMysqlUnsavedBadge));
        OnPropertyChanged(nameof(MysqlStatusBadgeText));
        if (!_isHydratingCloudStorage && MysqlSavedEnabled && !value && _config.IsConfigured && IsCloudAuthenticated)
        {
            _ = DisableCloudMysqlAsync();
        }
    }
    partial void OnMysqlSavedEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(IsMysqlPendingDisable));
        OnPropertyChanged(nameof(IsMysqlBadgeEnabled));
        OnPropertyChanged(nameof(IsMysqlUnsavedBadge));
        OnPropertyChanged(nameof(MysqlStatusBadgeText));
    }
    partial void OnMysqlModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsMysqlHybridMode));
        OnPropertyChanged(nameof(IsMysqlFullMigrateMode));
        OnPropertyChanged(nameof(MysqlStatusBadgeText));
    }
    partial void OnMysqlSslModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsMysqlLegacySkipVerifyVisible));
    }

    [RelayCommand]
    public void SelectMysqlMode(string mode)
    {
        MysqlMode = string.Equals(mode, "full_migrate", StringComparison.OrdinalIgnoreCase)
            ? "full_migrate"
            : "new_writes_only";
    }

    [ObservableProperty] private bool _r2Bound;
    [ObservableProperty] private string _r2UsageSummary = "未绑定 R2 存储桶";
    [ObservableProperty] private bool _b2Enabled;
    [ObservableProperty] private bool _b2SavedEnabled;
    public string R2StatusBadgeText => R2Bound ? "已绑定" : "未绑定";
    public bool IsB2PendingDisable => B2SavedEnabled && !B2Enabled;
    public bool IsB2BadgeEnabled => B2SavedEnabled && B2Enabled;
    public bool IsB2UnsavedBadge => (B2Enabled && !B2SavedEnabled) || IsB2PendingDisable;
    public string B2StatusBadgeText => IsB2PendingDisable
        ? "待停用"
        : (B2SavedEnabled ? "已启用" : (B2Enabled ? "待保存" : "未启用"));
    partial void OnR2BoundChanged(bool value) => OnPropertyChanged(nameof(R2StatusBadgeText));
    partial void OnB2EnabledChanged(bool value)
    {
        if (!value) B2SecretAccessKeyInput = string.Empty;
        OnPropertyChanged(nameof(IsB2PendingDisable));
        OnPropertyChanged(nameof(IsB2BadgeEnabled));
        OnPropertyChanged(nameof(IsB2UnsavedBadge));
        OnPropertyChanged(nameof(B2StatusBadgeText));
        if (!_isHydratingCloudStorage && B2SavedEnabled && !value && _config.IsConfigured && IsCloudAuthenticated)
        {
            _ = DisableCloudB2Async();
        }
    }
    partial void OnB2SavedEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(IsB2PendingDisable));
        OnPropertyChanged(nameof(IsB2BadgeEnabled));
        OnPropertyChanged(nameof(IsB2UnsavedBadge));
        OnPropertyChanged(nameof(B2StatusBadgeText));
    }
    [ObservableProperty] private int _b2ThresholdGb = 9;
    private string _b2ThresholdGbText = "9";
    private bool _syncingB2ThresholdText;
    public string B2ThresholdGbText
    {
        get => _b2ThresholdGbText;
        set
        {
            string incoming = value ?? string.Empty;
            string digits = SanitizeUnsignedIntDigits(incoming, 2);
            if (!string.Equals(_b2ThresholdGbText, digits, StringComparison.Ordinal) ||
                !string.Equals(incoming, digits, StringComparison.Ordinal))
            {
                _b2ThresholdGbText = digits;
                OnPropertyChanged(nameof(B2ThresholdGbText));
            }
            if (int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) &&
                parsed >= 1 && parsed <= 10 && B2ThresholdGb != parsed)
            {
                _syncingB2ThresholdText = true;
                try { B2ThresholdGb = parsed; }
                finally { _syncingB2ThresholdText = false; }
            }
        }
    }
    partial void OnB2ThresholdGbChanged(int value)
    {
        if (_syncingB2ThresholdText) return;
        SyncNumericText(ref _b2ThresholdGbText, Math.Clamp(value, 1, 10).ToString(CultureInfo.InvariantCulture), nameof(B2ThresholdGbText));
    }
    public void CommitB2ThresholdGbText()
    {
        int next = int.TryParse(_b2ThresholdGbText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed)
            ? Math.Clamp(parsed, 1, 10)
            : Math.Clamp(B2ThresholdGb, 1, 10);
        B2ThresholdGb = next;
        SyncNumericText(ref _b2ThresholdGbText, next.ToString(CultureInfo.InvariantCulture), nameof(B2ThresholdGbText));
    }
    [ObservableProperty] private string _b2Endpoint = string.Empty;
    [ObservableProperty] private string _b2Bucket = string.Empty;
    [ObservableProperty] private string _b2Region = string.Empty;
    [ObservableProperty] private string _b2AccessKeyId = string.Empty;
    [ObservableProperty] private string _b2SecretAccessKeyInput = string.Empty;
    [ObservableProperty] private bool _b2HasSavedSecret;
    [ObservableProperty] private string _b2KeyPrefix = string.Empty;
    [ObservableProperty] private bool _b2UseWorkerDirectProxy = true;
    [ObservableProperty] private string _b2RuntimeSummary = "未启用 Backblaze B2 溢出存储";
    [ObservableProperty] private string _cloudCleanupPreviewText = "点击「预览清理（12 个月前）」评估历史记录";

    private async Task LoadCloudStorageDetailsCoreAsync()
    {
        CancellationToken ct = SnapshotLifeToken();
        var tHub = LoadCloudHubAsync();
        var tMysql = _cloud.FetchCloudMysqlStatusAsync(_config, forceRefresh: false, ct);
        var tObj = _cloud.FetchCloudObjectStorageStatusAsync(_config, forceRefresh: false, ct);
        await Task.WhenAll(tHub, tMysql, tObj);

        bool prevHydrating = _isHydratingCloudStorage;
        _isHydratingCloudStorage = true;
        try
        {
            var m = tMysql.Result;
            MysqlSavedEnabled = m.SavedEnabled;
            MysqlEnabled = m.SavedEnabled;
            MysqlMode = string.IsNullOrWhiteSpace(m.Mode) ? "new_writes_only" : m.Mode;
            MysqlConnectionType = string.Equals(m.ConnectionType, "hyperdrive", StringComparison.OrdinalIgnoreCase) ? "hyperdrive" : "direct";
            MysqlHyperdriveBound = m.HyperdriveBound;
            MysqlHost = m.Host;
            MysqlPort = m.Port <= 0 ? 3306 : m.Port;
            MysqlPortText = MysqlPort.ToString(CultureInfo.InvariantCulture);
            MysqlDatabase = m.Database;
            MysqlUsername = m.Username;
            MysqlHasSavedPassword = m.HasSavedPassword;
            MysqlSslMode = CloudWorkerClient.NormalizeExternalMysqlSslMode(m.SslMode);
            MysqlTablePrefix = string.IsNullOrWhiteSpace(m.TablePrefix) ? "vrcx_" : m.TablePrefix;
            MysqlPasswordInput = string.Empty;
            MysqlRuntimeSummary = m.SavedEnabled
                ? (m.Connected
                    ? $"已连接 MySQL {m.MysqlVersion}（{(MysqlConnectionType == "hyperdrive" ? "Hyperdrive" : "直连")}）· 已存 {CloudDbQuotaItem.FormatBytes(m.UsedBytes)}（{m.TotalLogicalRows:N0} 条）· D1 待迁移 {m.PendingRows:N0} 条" + (m.D1Drained ? " · D1 已排空" : "")
                    : $"已启用但连接异常：{(string.IsNullOrWhiteSpace(m.Error) ? "请测试连接" : m.Error)}")
                : "未启用外部 MySQL 5.7+（当前默认写入 Cloudflare D1）";

            var o = tObj.Result;
            R2Bound = o.R2Bound;
            R2UsageSummary = o.R2Bound
                ? $"Cloudflare R2 已绑定 · {CloudDbQuotaItem.FormatBytes(o.R2Bytes)}（{o.R2Objects:N0} 个对象）" + (o.OverflowActive ? " · 已触发 B2 溢出" : "")
                : "Cloudflare R2 未绑定";
            B2SavedEnabled = o.B2Enabled;
            B2Enabled = o.B2Enabled;
            B2ThresholdGb = Math.Clamp(o.ThresholdGb, 1, 10);
            SyncNumericText(ref _b2ThresholdGbText, B2ThresholdGb.ToString(CultureInfo.InvariantCulture), nameof(B2ThresholdGbText));
            B2Endpoint = o.Endpoint;
            B2Bucket = o.Bucket;
            B2Region = o.Region;
            B2AccessKeyId = o.AccessKeyId;
            B2HasSavedSecret = o.HasSavedSecret;
            B2KeyPrefix = o.KeyPrefix;
            B2UseWorkerDirectProxy = o.UseWorkerDirectProxy;
            B2SecretAccessKeyInput = string.Empty;
            B2RuntimeSummary = o.B2Enabled
                ? $"Backblaze B2 已启用（阈值 {B2ThresholdGb} GB）· 已存 {CloudDbQuotaItem.FormatBytes(o.B2Bytes)}（{o.B2Objects:N0} 个对象）"
                : "未启用 Backblaze B2 溢出存储";
        }
        finally
        {
            _isHydratingCloudStorage = prevHydrating;
        }
    }

    [RelayCommand]
    public async Task LoadCloudStorageDetailsAsync()
    {
        if (!_config.IsConfigured || !IsCloudAuthenticated || IsCloudStorageExtraLoading) return;
        IsCloudStorageExtraLoading = true;
        try
        {
            await LoadCloudStorageDetailsCoreAsync();
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { CloudStorageStatusMessage = $"拉取云端存储配置失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudStorageExtraLoading = false; }
    }

    private bool TryValidateMysqlPortText(out int port)
    {
        string raw = (MysqlPortText ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw) || !int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) || parsed < 1 || parsed > 65535)
        {
            port = MysqlPort;
            CloudStorageStatusMessage = "MySQL 端口无效，请输入 1–65535 之间的纯数字端口号。";
            return false;
        }
        MysqlPort = parsed;
        port = parsed;
        return true;
    }

    [RelayCommand]
    public async Task TestCloudMysqlAsync()
    {
        if (IsCloudStorageExtraLoading) return;
        if (!TryValidateMysqlPortText(out int port)) return;
        IsCloudStorageExtraLoading = true;
        try
        {
            JToken? res = await _cloud.TestCloudMysqlConnectionAsync(_config, MysqlConnectionType, MysqlHost, port, MysqlDatabase, MysqlUsername, MysqlPasswordInput, MysqlSslMode, MysqlTablePrefix, SnapshotLifeToken());
            string ver = (res as JObject)?.Value<string>("mysqlVersion") ?? "MySQL";
            CloudStorageStatusMessage = $"MySQL 连接测试成功（{ver}）";
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { CloudStorageStatusMessage = $"MySQL 测试失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudStorageExtraLoading = false; }
    }

    [RelayCommand]
    public async Task SaveCloudMysqlAsync()
    {
        if (IsCloudStorageExtraLoading) return;
        int port = MysqlPort;
        if (MysqlEnabled && !TryValidateMysqlPortText(out port)) return;
        IsCloudStorageExtraLoading = true;
        try
        {
            await _cloud.SaveCloudMysqlConfigAsync(_config, MysqlEnabled, MysqlMode, MysqlConnectionType, MysqlHost, port, MysqlDatabase, MysqlUsername, MysqlPasswordInput, MysqlSslMode, MysqlTablePrefix, SnapshotLifeToken());
            MysqlPasswordInput = string.Empty;
            CloudStorageStatusMessage = MysqlEnabled ? "外部 MySQL 配置已保存至云端。" : "外部 MySQL 已停用，业务写入已回切 Cloudflare D1。";
            await LoadCloudStorageDetailsCoreAsync();
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { CloudStorageStatusMessage = $"保存 MySQL 失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudStorageExtraLoading = false; }
    }

    [RelayCommand]
    public async Task DisableCloudMysqlAsync()
    {
        if (IsCloudStorageExtraLoading || !MysqlSavedEnabled) return;
        IsCloudStorageExtraLoading = true;
        bool disabledOnCloud = false;
        try
        {
            await _cloud.DisableCloudMysqlConfigAsync(_config, SnapshotLifeToken());
            disabledOnCloud = true;
            MysqlPasswordInput = string.Empty;
            MysqlSavedEnabled = false;
            RollbackMysqlEnabledWithoutTrigger(false);
            MysqlRuntimeSummary = "未启用外部 MySQL 5.7+（当前默认写入 Cloudflare D1）";
            CloudStorageStatusMessage = "外部 MySQL 已停用，业务写入已回切 Cloudflare D1。";
        }
        catch (CloudUnauthorizedException uex)
        {
            MysqlPasswordInput = string.Empty;
            RollbackMysqlEnabledWithoutTrigger(true);
            HandleCloudUnauthorized(uex.Message);
        }
        catch (Exception ex)
        {
            MysqlPasswordInput = string.Empty;
            RollbackMysqlEnabledWithoutTrigger(true);
            CloudStorageStatusMessage = $"停用 MySQL 失败：{FormatFriendlyError(ex)}";
        }
        finally
        {
            if (disabledOnCloud)
            {
                try { await LoadCloudStorageDetailsCoreAsync(); }
                catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
                catch (OperationCanceledException) { /* already disabled on cloud */ }
                catch { /* already disabled on cloud; never roll back toggle on transient refresh error */ }
            }
            IsCloudStorageExtraLoading = false;
        }
    }

    private void RollbackMysqlEnabledWithoutTrigger(bool value)
    {
        bool prev = _isHydratingCloudStorage;
        _isHydratingCloudStorage = true;
        try { MysqlEnabled = value; }
        finally { _isHydratingCloudStorage = prev; }
    }

    [RelayCommand]
    public async Task RunCloudMysqlMigrateBatchAsync()
    {
        if (IsCloudStorageExtraLoading) return;
        IsCloudStorageExtraLoading = true;
        try
        {
            await _cloud.RunCloudMysqlMigrateBatchAsync(_config, SnapshotLifeToken());
            CloudStorageStatusMessage = "已执行一批 D1 → MySQL 历史切片迁移。";
            await LoadCloudStorageDetailsCoreAsync();
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { CloudStorageStatusMessage = $"迁移切片失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudStorageExtraLoading = false; }
    }

    [RelayCommand]
    public async Task TestCloudB2Async()
    {
        if (IsCloudStorageExtraLoading) return;
        IsCloudStorageExtraLoading = true;
        try
        {
            await _cloud.TestCloudObjectStorageAsync(_config, B2Endpoint, B2Bucket, B2Region, B2AccessKeyId, B2SecretAccessKeyInput, B2KeyPrefix, SnapshotLifeToken());
            CloudStorageStatusMessage = "Backblaze B2 对象存储连接测试通过。";
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { CloudStorageStatusMessage = $"B2 测试失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudStorageExtraLoading = false; }
    }

    [RelayCommand]
    public async Task SaveCloudB2Async()
    {
        if (IsCloudStorageExtraLoading) return;
        IsCloudStorageExtraLoading = true;
        try
        {
            CommitB2ThresholdGbText();
            await _cloud.SaveCloudObjectStorageConfigAsync(_config, B2Enabled, Math.Clamp(B2ThresholdGb, 1, 10), B2Endpoint, B2Bucket, B2Region, B2AccessKeyId, B2SecretAccessKeyInput, B2KeyPrefix, B2UseWorkerDirectProxy, SnapshotLifeToken());
            B2SecretAccessKeyInput = string.Empty;
            CloudStorageStatusMessage = B2Enabled ? "对象存储溢出配置已保存至云端。" : "Backblaze B2 溢出存储已停用。";
            await LoadCloudStorageDetailsCoreAsync();
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { CloudStorageStatusMessage = $"保存 B2 失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudStorageExtraLoading = false; }
    }

    [RelayCommand]
    public async Task DisableCloudB2Async()
    {
        if (IsCloudStorageExtraLoading || !B2SavedEnabled) return;
        IsCloudStorageExtraLoading = true;
        bool disabledOnCloud = false;
        try
        {
            await _cloud.DisableCloudObjectStorageConfigAsync(_config, SnapshotLifeToken());
            disabledOnCloud = true;
            B2SecretAccessKeyInput = string.Empty;
            B2SavedEnabled = false;
            RollbackB2EnabledWithoutTrigger(false);
            B2RuntimeSummary = "未启用 Backblaze B2 溢出存储";
            CloudStorageStatusMessage = "Backblaze B2 溢出存储已停用。";
        }
        catch (CloudUnauthorizedException uex)
        {
            B2SecretAccessKeyInput = string.Empty;
            RollbackB2EnabledWithoutTrigger(true);
            HandleCloudUnauthorized(uex.Message);
        }
        catch (Exception ex)
        {
            B2SecretAccessKeyInput = string.Empty;
            RollbackB2EnabledWithoutTrigger(true);
            CloudStorageStatusMessage = $"停用 B2 失败：{FormatFriendlyError(ex)}";
        }
        finally
        {
            if (disabledOnCloud)
            {
                try { await LoadCloudStorageDetailsCoreAsync(); }
                catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
                catch (OperationCanceledException) { /* already disabled on cloud */ }
                catch { /* already disabled on cloud; never roll back toggle on transient refresh error */ }
            }
            IsCloudStorageExtraLoading = false;
        }
    }

    private void RollbackB2EnabledWithoutTrigger(bool value)
    {
        bool prev = _isHydratingCloudStorage;
        _isHydratingCloudStorage = true;
        try { B2Enabled = value; }
        finally { _isHydratingCloudStorage = prev; }
    }

    [RelayCommand]
    public async Task RunCloudCompactBatchAsync()
    {
        if (IsCloudStorageExtraLoading) return;
        IsCloudStorageExtraLoading = true;
        try
        {
            JToken? res = await _cloud.RunCloudStorageCompactBatchAsync(_config, 0, SnapshotLifeToken());
            var robj = res as JObject;
            long packed = robj?.Value<long?>("totalPackedRows")
                ?? ((robj?.Value<long?>("corePackedRows") ?? 0)
                    + (robj?.Value<long?>("gamelogPackedRows") ?? 0)
                    + (robj?.Value<long?>("feedPackedRows") ?? 0)
                    + (robj?.Value<long?>("legacyPackedRows") ?? 0)
                    + (robj?.Value<long?>("chatPackedRows") ?? 0));
            long chunks = robj?.Value<long?>("totalChunksCreated") ?? 0;
            long pruned = robj?.Value<long?>("totalPrunedRows") ?? 0;
            long savedBytes = robj?.Value<long?>("totalBytesSaved") ?? 0;
            CloudStorageStatusMessage = packed > 0 || pruned > 0 || savedBytes > 0
                ? $"云端压缩完成：归档 {packed:N0} 条（新增 {chunks:N0} 片）、清理 {pruned:N0} 条、节省 {CloudDbQuotaItem.FormatBytes(savedBytes)}。"
                : "云端存储紧凑压缩已执行完毕（暂无需要新增压缩的分片）。";
            await LoadCloudHubAsync();
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { CloudStorageStatusMessage = $"压缩失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudStorageExtraLoading = false; }
    }

    [RelayCommand]
    public async Task PreviewCloudCleanupAsync()
    {
        if (IsCloudStorageExtraLoading) return;
        IsCloudStorageExtraLoading = true;
        try
        {
            JToken? res = await _cloud.FetchCloudCleanupPreviewAsync(_config, 12, true, SnapshotLifeToken());
            long rows = (res as JObject)?.Value<long?>("totalRows") ?? (res as JObject)?.Value<long?>("deletableRows") ?? 0;
            CloudCleanupPreviewText = rows > 0
                ? $"12 个月前可清理历史记录：约 {rows:N0} 条（可在网页端安全确认执行）"
                : "当前暂无超过 12 个月的可清理记录";
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { CloudCleanupPreviewText = $"清理预览失败：{FormatFriendlyError(ex)}"; }
        finally { IsCloudStorageExtraLoading = false; }
    }

    // Tab 5: Interface (1:1 Web InterfaceTab.vue synced with cloud `vrcx_config`)
    [ObservableProperty] private string _cloudAppFontFamily = "inter";
    [ObservableProperty] private bool _displayVrcProfileThemes = true;
    [ObservableProperty] private bool _displayVrcProfileBackgrounds = true;
    [ObservableProperty] private double _profileBackgroundOpacity = 0.5;
    private string _profileBackgroundOpacityText = "0.50";
    public string ProfileBackgroundOpacityText
    {
        get => _profileBackgroundOpacityText;
        set
        {
            string incoming = value ?? string.Empty;
            string clean = SanitizeUnitIntervalDecimal(incoming, 4);
            if (!string.Equals(_profileBackgroundOpacityText, clean, StringComparison.Ordinal) ||
                !string.Equals(incoming, clean, StringComparison.Ordinal))
            {
                _profileBackgroundOpacityText = clean;
                OnPropertyChanged(nameof(ProfileBackgroundOpacityText));
            }
        }
    }
    public void CommitProfileBackgroundOpacityText()
    {
        double currentSafe = Math.Round(Math.Clamp(double.IsFinite(ProfileBackgroundOpacity) ? ProfileBackgroundOpacity : 0.5, 0d, 1d), 2, MidpointRounding.AwayFromZero);
        if (!_config.IsConfigured || !IsCloudAuthenticated || _isHydratingConfig || _suppressCloudSettingsSync)
        {
            SyncNumericText(ref _profileBackgroundOpacityText, currentSafe.ToString("0.00", CultureInfo.InvariantCulture), nameof(ProfileBackgroundOpacityText));
            return;
        }
        double clamped = double.TryParse(_profileBackgroundOpacityText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double parsed) && double.IsFinite(parsed)
            ? Math.Round(Math.Clamp(parsed, 0d, 1d), 2, MidpointRounding.AwayFromZero)
            : currentSafe;
        if (Math.Abs(ProfileBackgroundOpacity - clamped) >= 0.0001)
        {
            ProfileBackgroundOpacity = clamped;
        }
        SyncNumericText(ref _profileBackgroundOpacityText, clamped.ToString("0.00", CultureInfo.InvariantCulture), nameof(ProfileBackgroundOpacityText));
    }
    [ObservableProperty] private bool _displayVrcProfileCosmetics = true;
    [ObservableProperty] private bool _showUserNotesInDialog = true;
    [ObservableProperty] private bool _showUserMemosInDialog = true;
    [ObservableProperty] private bool _showInstanceIdInLocation;
    [ObservableProperty] private bool _showUserNicknames = true;
    [ObservableProperty] private bool _isAgeGatedInstancesVisible = true;
    [ObservableProperty] private bool _isClosedInstancesVisible;
    [ObservableProperty] private bool _isDataTableStriped;
    [ObservableProperty] private bool _accessibleStatusIndicators;
    [ObservableProperty] private bool _sortFavoritesByDate;
    [ObservableProperty] private bool _instanceUsersSortAlphabetical;
    [ObservableProperty] private bool _forceIsoDateFormat;
    [ObservableProperty] private string _weekStartsOn = "1";

    // Tab 6: Social (1:1 Web SocialTab.vue)
    [ObservableProperty] private bool _recentActionCooldownEnabled;
    [ObservableProperty] private int _recentActionCooldownMinutes = 5;
    private string _recentActionCooldownMinutesText = "5";
    public string RecentActionCooldownMinutesText
    {
        get => _recentActionCooldownMinutesText;
        set
        {
            string incoming = value ?? string.Empty;
            string digits = SanitizeUnsignedIntDigits(incoming, 4);
            if (!string.Equals(_recentActionCooldownMinutesText, digits, StringComparison.Ordinal) ||
                !string.Equals(incoming, digits, StringComparison.Ordinal))
            {
                _recentActionCooldownMinutesText = digits;
                OnPropertyChanged(nameof(RecentActionCooldownMinutesText));
            }
        }
    }
    public void CommitRecentActionCooldownMinutesText()
    {
        int currentSafe = Math.Clamp(RecentActionCooldownMinutes, 1, 1440);
        if (!_config.IsConfigured || !IsCloudAuthenticated || _isHydratingConfig || _suppressCloudSettingsSync)
        {
            SyncNumericText(ref _recentActionCooldownMinutesText, currentSafe.ToString(CultureInfo.InvariantCulture), nameof(RecentActionCooldownMinutesText));
            return;
        }
        int clamped = int.TryParse(_recentActionCooldownMinutesText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed)
            ? Math.Clamp(parsed, 1, 1440)
            : currentSafe;
        if (RecentActionCooldownMinutes != clamped)
        {
            RecentActionCooldownMinutes = clamped;
        }
        SyncNumericText(ref _recentActionCooldownMinutesText, clamped.ToString(CultureInfo.InvariantCulture), nameof(RecentActionCooldownMinutesText));
    }
    [ObservableProperty] private bool _autoDeclineFriendRequests;
    [ObservableProperty] private string _vipFavoriteGroupsText = string.Empty;

    // Tab 7: Notifications (1:1 Web NotificationsTab.vue)
    [ObservableProperty] private bool _inventoryBundleNotifications = true;
    [ObservableProperty] private bool _freeStoreItemNotifications = true;
    [ObservableProperty] private string _desktopToastCondition = "Always";
    [ObservableProperty] private bool _queueReadyAlarm = true;
    [ObservableProperty] private string _notificationTtsCondition = "Never";
    [ObservableProperty] private bool _notificationTtsUseNickname;
    public bool CanToggleTtsUseNickname =>
        !string.Equals(NotificationTtsCondition, "Never", StringComparison.OrdinalIgnoreCase);
    public bool IsCurrentUserBusyForNotifWarning =>
        string.Equals(CurrentUser?.Status, "busy", StringComparison.OrdinalIgnoreCase);

    // Tab 8: Integrations (1:1 Web IntegrationsTab.vue)
    [ObservableProperty] private bool _discordWorldIntegration = true;
    [ObservableProperty] private bool _discordInstance = true;
    [ObservableProperty] private bool _discordShowPlatform = true;
    [ObservableProperty] private bool _discordJoinButton = true;
    [ObservableProperty] private bool _discordShowImages = true;
    [ObservableProperty] private bool _discordMediaImage = true;
    [ObservableProperty] private bool _discordWorldNameAsStatus;
    public bool CanToggleDiscordPlatform => DiscordRpcEnabled && DiscordInstance;
    public bool CanToggleDiscordMediaCover => DiscordRpcEnabled && DiscordShowImages;
    [ObservableProperty] private bool _youTubeApiEnabled;
    [ObservableProperty] private string _youTubeApiKeyInput = string.Empty;

    public bool SettingsTranslationApiEnabled
    {
        get => CloudTranslationApi?.TranslationApiEnabled == true;
        set
        {
            if (CloudTranslationApi == null || CloudTranslationApi.TranslationApiEnabled == value) return;
            var updated = CloudTranslationApi.Clone();
            updated.TranslationApiEnabled = value;
            _ = SaveCloudTranslationApiConfigAsync(updated);
        }
    }

    // Tab 9: Advanced (1:1 Web AdvancedTab.vue + Desktop SWR Cache)
    [ObservableProperty] private CloudTableSizesDto _cloudTableSizes = new();
    [ObservableProperty] private bool _isCloudTableSizesLoading;
    [ObservableProperty] private string _vrchatOnlineStatsText = "点击「刷新」获取 VRChat 在线人数与活跃实例";
    [ObservableProperty] private string _cloudVrchatConfigJsonText = string.Empty;
    public bool HasCloudVrchatConfigJson => !string.IsNullOrWhiteSpace(CloudVrchatConfigJsonText);
    public int CachedUsersCount => AllFriends.Count + _playerPublicProfileCache.Count;
    public int CachedWorldsCount => _playerListWorldCache.Count + HotWorlds.Count;
    public int CachedAvatarsCount => MyAvatars.Count;
    public int CachedGroupsCount => ActiveGroupInstances.Count;

    partial void OnCloudVrchatConfigJsonTextChanged(string value) => OnPropertyChanged(nameof(HasCloudVrchatConfigJson));

    public static string ToCloudConfigKey(string rawKey) => CloudWorkerClient.ToCloudConfigKey(rawKey);

    private static bool TryGetCloudPref(Dictionary<string, string> cfgs, string rawKey, out string value)
    {
        string transformed = ToCloudConfigKey(rawKey);
        if (cfgs.TryGetValue(transformed, out string? v1) && v1 != null)
        {
            value = v1;
            return true;
        }
        if (cfgs.TryGetValue(rawKey, out string? v2) && v2 != null)
        {
            value = v2;
            return true;
        }
        value = string.Empty;
        return false;
    }

    // Sync cloud config hooks for Interface / Social / Notifications / Integrations (with live desktop runtime consumption)
    partial void OnCloudAppFontFamilyChanged(string value)
    {
        string normalized = CloudWorkerClient.NormalizeCloudFontFamilyKey(value);
        if (!string.Equals(normalized, value, StringComparison.Ordinal))
        {
            CloudAppFontFamily = normalized;
            return;
        }
        ApplyRuntimeCloudFontFamily(normalized);
        SyncCloudPrefIfUserEdit("VRCX_fontFamily", normalized);
    }
    partial void OnDisplayVrcProfileThemesChanged(bool value) => SyncCloudPrefIfUserEdit("VRCX_displayVRCProfileThemes", value ? "true" : "false");
    partial void OnDisplayVrcProfileBackgroundsChanged(bool value) => SyncCloudPrefIfUserEdit("VRCX_displayVRCProfileBackgrounds", value ? "true" : "false");
    partial void OnProfileBackgroundOpacityChanged(double value)
    {
        double clamped = Math.Round(Math.Clamp(double.IsFinite(value) ? value : 0.5, 0d, 1d), 2, MidpointRounding.AwayFromZero);
        string formatted = clamped.ToString("0.00", CultureInfo.InvariantCulture);
        SyncNumericText(ref _profileBackgroundOpacityText, formatted, nameof(ProfileBackgroundOpacityText));
        SyncCloudPrefIfUserEdit("VRCX_profileBackgroundOpacity", formatted);
    }
    partial void OnDisplayVrcProfileCosmeticsChanged(bool value) => SyncCloudPrefIfUserEdit("VRCX_displayVRCProfileCosmetics", value ? "true" : "false");
    partial void OnShowUserNotesInDialogChanged(bool value) => SyncCloudPrefIfUserEdit("VRCX_hideUserNotes", (!value) ? "true" : "false");
    partial void OnShowUserMemosInDialogChanged(bool value) => SyncCloudPrefIfUserEdit("VRCX_hideUserMemos", (!value) ? "true" : "false");
    partial void OnShowInstanceIdInLocationChanged(bool value)
    {
        OnPropertyChanged(nameof(CurrentInstanceLocationDisplay));
        SyncCloudPrefIfUserEdit("VRCX_showInstanceIdInLocation", value ? "true" : "false");
    }
    partial void OnShowUserNicknamesChanged(bool value) => SyncCloudPrefIfUserEdit("VRCX_hideNicknames", (!value) ? "true" : "false");
    partial void OnIsAgeGatedInstancesVisibleChanged(bool value) => SyncCloudPrefIfUserEdit("VRCX_isAgeGatedInstancesVisible", value ? "true" : "false");
    partial void OnIsClosedInstancesVisibleChanged(bool value) => SyncCloudPrefIfUserEdit("VRCX_isClosedInstancesVisible", value ? "true" : "false");
    partial void OnIsDataTableStripedChanged(bool value) => SyncCloudPrefIfUserEdit("VRCX_dataTableStriped", value ? "true" : "false");
    partial void OnAccessibleStatusIndicatorsChanged(bool value) => SyncCloudPrefIfUserEdit("VRCX_accessibleStatusIndicators", value ? "true" : "false");
    partial void OnSortFavoritesByDateChanged(bool value)
    {
        if (!_isHydratingConfig)
        {
            FavoriteSortBy = value ? "created" : "name";
            RebuildFavoritesSplitView();
        }
        SyncCloudPrefIfUserEdit("VRCX_sortFavorites", value ? "true" : "false");
    }
    partial void OnInstanceUsersSortAlphabeticalChanged(bool value)
    {
        if (!_isHydratingConfig)
        {
            PlayerListSortColumn = value ? "displayname" : "timer";
            PlayerListSortDesc = !value;
            ApplySortedInstancePlayers(InstancePlayers.ToList());
        }
        SyncCloudPrefIfUserEdit("VRCX_instanceUsersSortAlphabetical", value ? "true" : "false");
    }
    partial void OnForceIsoDateFormatChanged(bool value) => SyncCloudPrefIfUserEdit("VRCX_dtIsoFormat", value ? "true" : "false");
    partial void OnWeekStartsOnChanged(string value) => SyncCloudPrefIfUserEdit("VRCX_weekStartsOn", value);
    partial void OnRecentActionCooldownEnabledChanged(bool value) => SyncCloudPrefIfUserEdit("VRCX_recentActionCooldownEnabled", value ? "true" : "false");
    partial void OnRecentActionCooldownMinutesChanged(int value)
    {
        int clamped = Math.Clamp(value, 1, 1440);
        string formatted = clamped.ToString(CultureInfo.InvariantCulture);
        SyncNumericText(ref _recentActionCooldownMinutesText, formatted, nameof(RecentActionCooldownMinutesText));
        SyncCloudPrefIfUserEdit("VRCX_recentActionCooldownMinutes", formatted);
    }
    partial void OnAutoDeclineFriendRequestsChanged(bool value) => SyncCloudPrefIfUserEdit("VRCX_autoDeclineFriendRequests", value ? "true" : "false");
    partial void OnInventoryBundleNotificationsChanged(bool value) => SyncCloudPrefIfUserEdit("VRCX_inventoryBundleNotifications", value ? "true" : "false");
    partial void OnFreeStoreItemNotificationsChanged(bool value) => SyncCloudPrefIfUserEdit("VRCX_freeStoreItemNotifications", value ? "true" : "false");
    partial void OnDesktopToastConditionChanged(string value)
    {
        NotifyDesktopEnabled = !string.Equals(value, "Never", StringComparison.OrdinalIgnoreCase);
        SyncCloudPrefIfUserEdit("VRCX_desktopToast", value);
    }
    partial void OnQueueReadyAlarmChanged(bool value) => SyncCloudPrefIfUserEdit("VRCX_queueReadyAlarm", value ? "true" : "false");
    partial void OnNotificationTtsConditionChanged(string value)
    {
        OnPropertyChanged(nameof(CanToggleTtsUseNickname));
        SyncCloudPrefIfUserEdit("VRCX_notificationTTS", value);
    }
    partial void OnNotificationTtsUseNicknameChanged(bool value) => SyncCloudPrefIfUserEdit("VRCX_notificationTTSNickName", value ? "true" : "false");
    partial void OnDiscordWorldIntegrationChanged(bool value)
    {
        if (!_isHydratingConfig) UpdateLocalDiscordFromState();
        SyncCloudPrefIfUserEdit("discordWorldIntegration", value ? "true" : "false");
    }
    partial void OnDiscordInstanceChanged(bool value)
    {
        OnPropertyChanged(nameof(CanToggleDiscordPlatform));
        if (!_isHydratingConfig) UpdateLocalDiscordFromState();
        SyncCloudPrefIfUserEdit("discordInstance", value ? "true" : "false");
    }
    partial void OnDiscordShowPlatformChanged(bool value)
    {
        if (!_isHydratingConfig) UpdateLocalDiscordFromState();
        SyncCloudPrefIfUserEdit("discordShowPlatform", value ? "true" : "false");
    }
    partial void OnDiscordJoinButtonChanged(bool value)
    {
        if (!_isHydratingConfig) UpdateLocalDiscordFromState();
        SyncCloudPrefIfUserEdit("discordJoinButton", value ? "true" : "false");
    }
    partial void OnDiscordShowImagesChanged(bool value)
    {
        OnPropertyChanged(nameof(CanToggleDiscordMediaCover));
        if (!_isHydratingConfig) UpdateLocalDiscordFromState();
        SyncCloudPrefIfUserEdit("discordHideImage", (!value) ? "true" : "false");
    }
    partial void OnDiscordMediaImageChanged(bool value)
    {
        if (!_isHydratingConfig) UpdateLocalDiscordFromState();
        SyncCloudPrefIfUserEdit("discordMediaImage", value ? "true" : "false");
    }
    partial void OnDiscordWorldNameAsStatusChanged(bool value)
    {
        if (!_isHydratingConfig) UpdateLocalDiscordFromState();
        SyncCloudPrefIfUserEdit("discordWorldNameAsDiscordStatus", value ? "true" : "false");
    }
    partial void OnYouTubeApiEnabledChanged(bool value) => SyncCloudPrefIfUserEdit("VRCX_youtubeAPI", value ? "true" : "false");

    private static void ApplyRuntimeCloudFontFamily(string rawFont)
    {
        try
        {
            if (Avalonia.Application.Current == null) return;
            string fontName = CloudWorkerClient.NormalizeCloudFontFamilyKey(rawFont) switch
            {
                "noto_sans" => "avares://云VRCXD/Assets/Fonts#Noto Sans SC, Noto Sans CJK SC, Microsoft YaHei UI, Segoe UI, sans-serif",
                "system_ui" => "Segoe UI, Microsoft YaHei UI, avares://云VRCXD/Assets/Fonts#Noto Sans SC, sans-serif",
                "jetbrains_mono" => "Cascadia Mono, Consolas, JetBrains Mono, avares://云VRCXD/Assets/Fonts#Noto Sans SC, monospace",
                _ => "avares://Avalonia.Fonts.Inter/Assets#Inter, avares://云VRCXD/Assets/Fonts#Noto Sans SC, Segoe UI Emoji, sans-serif"
            };
            Avalonia.Application.Current.Resources["AppFontFamily"] = new Avalonia.Media.FontFamily(fontName);
        }
        catch { /* ignore font swap errors on headless hosts */ }
    }

    private void SyncCloudPrefIfUserEdit(string key, string value)
    {
        if (_suppressCloudSettingsSync || _isHydratingConfig || !_config.IsConfigured || !IsCloudAuthenticated) return;
        _ = SaveCloudConfigKeyQuietlyAsync(ToCloudConfigKey(key), value);
    }

    private async Task SaveCloudConfigKeyQuietlyAsync(string key, string value, string? toastMessage = null)
    {
        if (!_config.IsConfigured || !IsCloudAuthenticated || Volatile.Read(ref _disposed) != 0) return;
        try
        {
            string wireKey = ToCloudConfigKey(key);
            await _cloud.SaveCloudConfigPatchAsync(_config, new Dictionary<string, string> { [wireKey] = value }, SnapshotLifeToken());
            if (!string.IsNullOrWhiteSpace(toastMessage))
            {
                GlobalStatusMessage = toastMessage;
            }
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { GlobalStatusMessage = $"保存云端偏好失败：{FormatFriendlyError(ex)}"; }
    }

    private void ApplyCloudConfigsDictionary(Dictionary<string, string> cfgs)
    {
        static bool ReadBool(Dictionary<string, string> d, string key, bool fallback) =>
            TryGetCloudPref(d, key, out string v) && !string.IsNullOrWhiteSpace(v)
                ? string.Equals(v.Trim(), "true", StringComparison.OrdinalIgnoreCase) || v.Trim() == "1"
                : fallback;
        static int ReadInt(Dictionary<string, string> d, string key, int fallback, int min, int max) =>
            TryGetCloudPref(d, key, out string v) && int.TryParse(v, out int n) ? Math.Clamp(n, min, max) : fallback;
        static double ReadDouble(Dictionary<string, string> d, string key, double fallback, double min, double max) =>
            TryGetCloudPref(d, key, out string v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) ? Math.Clamp(n, min, max) : fallback;

        bool prev = _suppressCloudSettingsSync;
        _suppressCloudSettingsSync = true;
        try
        {
            if (TryGetCloudPref(cfgs, "cloud:webSyncIntervalSeconds", out string syncSec) && int.TryParse(syncSec, out int si))
                CloudWebSyncIntervalSeconds = Math.Clamp(si, 60, 3600);
            if (TryGetCloudPref(cfgs, "VRCX_fontFamily", out string font) && !string.IsNullOrWhiteSpace(font))
                CloudAppFontFamily = CloudWorkerClient.NormalizeCloudFontFamilyKey(font);
            DisplayVrcProfileThemes = ReadBool(cfgs, "VRCX_displayVRCProfileThemes", DisplayVrcProfileThemes);
            DisplayVrcProfileBackgrounds = ReadBool(cfgs, "VRCX_displayVRCProfileBackgrounds", DisplayVrcProfileBackgrounds);
            ProfileBackgroundOpacity = Math.Round(ReadDouble(cfgs, "VRCX_profileBackgroundOpacity", ProfileBackgroundOpacity, 0, 1), 2, MidpointRounding.AwayFromZero);
            SyncNumericText(ref _profileBackgroundOpacityText, Math.Clamp(ProfileBackgroundOpacity, 0d, 1d).ToString("0.00", CultureInfo.InvariantCulture), nameof(ProfileBackgroundOpacityText));
            DisplayVrcProfileCosmetics = ReadBool(cfgs, "VRCX_displayVRCProfileCosmetics", DisplayVrcProfileCosmetics);
            ShowUserNotesInDialog = !ReadBool(cfgs, "VRCX_hideUserNotes", !ShowUserNotesInDialog);
            ShowUserMemosInDialog = !ReadBool(cfgs, "VRCX_hideUserMemos", !ShowUserMemosInDialog);
            ShowInstanceIdInLocation = ReadBool(cfgs, "VRCX_showInstanceIdInLocation", ShowInstanceIdInLocation);
            ShowUserNicknames = !ReadBool(cfgs, "VRCX_hideNicknames", !ShowUserNicknames);
            IsAgeGatedInstancesVisible = ReadBool(cfgs, "VRCX_isAgeGatedInstancesVisible", IsAgeGatedInstancesVisible);
            IsClosedInstancesVisible = ReadBool(cfgs, "VRCX_isClosedInstancesVisible", IsClosedInstancesVisible);
            IsDataTableStriped = TryGetCloudPref(cfgs, "VRCX_dataTableStriped", out _)
                ? ReadBool(cfgs, "VRCX_dataTableStriped", IsDataTableStriped)
                : ReadBool(cfgs, "VRCX_isDataTableStriped", IsDataTableStriped);
            AccessibleStatusIndicators = ReadBool(cfgs, "VRCX_accessibleStatusIndicators", AccessibleStatusIndicators);
            SortFavoritesByDate = ReadBool(cfgs, "VRCX_sortFavorites", SortFavoritesByDate);
            InstanceUsersSortAlphabetical = ReadBool(cfgs, "VRCX_instanceUsersSortAlphabetical", InstanceUsersSortAlphabetical);
            if (TryGetCloudPref(cfgs, "VRCX_dtHour12", out _))
                Use24HourClock = !ReadBool(cfgs, "VRCX_dtHour12", !Use24HourClock);
            ForceIsoDateFormat = ReadBool(cfgs, "VRCX_dtIsoFormat", ForceIsoDateFormat);
            if (TryGetCloudPref(cfgs, "VRCX_weekStartsOn", out string ws) && ws is "0" or "1" or "6")
                WeekStartsOn = ws;
            RecentActionCooldownEnabled = ReadBool(cfgs, "VRCX_recentActionCooldownEnabled", RecentActionCooldownEnabled);
            RecentActionCooldownMinutes = ReadInt(cfgs, "VRCX_recentActionCooldownMinutes", RecentActionCooldownMinutes, 1, 1440);
            SyncNumericText(ref _recentActionCooldownMinutesText, Math.Clamp(RecentActionCooldownMinutes, 1, 1440).ToString(CultureInfo.InvariantCulture), nameof(RecentActionCooldownMinutesText));
            AutoDeclineFriendRequests = ReadBool(cfgs, "VRCX_autoDeclineFriendRequests", AutoDeclineFriendRequests);
            if (TryGetCloudPref(cfgs, "VRCX_localFavoriteFriendsGroups", out string vipGrps))
                VipFavoriteGroupsText = CloudWorkerClient.ParseVipFavoriteGroupsDisplay(vipGrps);
            InventoryBundleNotifications = ReadBool(cfgs, "VRCX_inventoryBundleNotifications", InventoryBundleNotifications);
            FreeStoreItemNotifications = ReadBool(cfgs, "VRCX_freeStoreItemNotifications", FreeStoreItemNotifications);
            if (TryGetCloudPref(cfgs, "VRCX_desktopToast", out string dt) && !string.IsNullOrWhiteSpace(dt))
                DesktopToastCondition = dt.Trim();
            QueueReadyAlarm = ReadBool(cfgs, "VRCX_queueReadyAlarm", QueueReadyAlarm);
            if (TryGetCloudPref(cfgs, "VRCX_notificationTTS", out string tts) && !string.IsNullOrWhiteSpace(tts))
                NotificationTtsCondition = tts.Trim();
            NotificationTtsUseNickname = ReadBool(cfgs, "VRCX_notificationTTSNickName", NotificationTtsUseNickname);
            DiscordWorldIntegration = ReadBool(cfgs, "discordWorldIntegration", DiscordWorldIntegration);
            DiscordInstance = ReadBool(cfgs, "discordInstance", DiscordInstance);
            DiscordShowPlatform = ReadBool(cfgs, "discordShowPlatform", DiscordShowPlatform);
            DiscordJoinButton = ReadBool(cfgs, "discordJoinButton", DiscordJoinButton);
            DiscordShowImages = !ReadBool(cfgs, "discordHideImage", !DiscordShowImages);
            DiscordMediaImage = ReadBool(cfgs, "discordMediaImage", DiscordMediaImage);
            DiscordWorldNameAsStatus = ReadBool(cfgs, "discordWorldNameAsDiscordStatus", DiscordWorldNameAsStatus);
            YouTubeApiEnabled = ReadBool(cfgs, "VRCX_youtubeAPI", YouTubeApiEnabled);
        }
        finally
        {
            _suppressCloudSettingsSync = prev;
        }
        OnPropertyChanged(nameof(SettingsTranslationApiEnabled));
    }

    [RelayCommand]
    public void SetSortFavoritesByDate(string raw) =>
        SortFavoritesByDate = string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    public void SetInstanceUsersSortAlphabetical(string raw) =>
        InstanceUsersSortAlphabetical = string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    public void SetUse24HourClock(string raw) =>
        Use24HourClock = string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    public async Task SaveYouTubeApiKeyAsync()
    {
        await SaveCloudConfigKeyQuietlyAsync("VRCX_youtubeAPIKey", (YouTubeApiKeyInput ?? string.Empty).Trim(), "YouTube API Key 已保存至云端");
        YouTubeApiKeyInput = string.Empty;
    }

    [RelayCommand]
    public async Task SaveVipFavoriteGroupsAsync()
    {
        string jsonArray = CloudWorkerClient.SerializeVipFavoriteGroupsJson(VipFavoriteGroupsText);
        VipFavoriteGroupsText = CloudWorkerClient.ParseVipFavoriteGroupsDisplay(jsonArray);
        await SaveCloudConfigKeyQuietlyAsync("VRCX_localFavoriteFriendsGroups", jsonArray, "特别关注好友分组设置已保存至云端");
    }

    [RelayCommand]
    public void RefreshSwrCacheStats()
    {
        SwrCacheStats stats = _swrCache.GetStats();
        SwrCacheEntryCount = stats.EntryCount;
        SwrCacheSizeText = CloudDbQuotaItem.FormatBytes(stats.TotalBytes);
        OnPropertyChanged(nameof(CachedUsersCount));
        OnPropertyChanged(nameof(CachedWorldsCount));
        OnPropertyChanged(nameof(CachedAvatarsCount));
        OnPropertyChanged(nameof(CachedGroupsCount));
    }

    [RelayCommand]
    public void ClearSwrCache()
    {
        _swrCache.ClearAll();
        RefreshSwrCacheStats();
        GlobalStatusMessage = "已清空本地接口缓存，下次加载将直接拉取云端最新数据";
    }

    [RelayCommand]
    public async Task RefreshCloudTableSizesAsync()
    {
        if (!_config.IsConfigured || !IsCloudAuthenticated) return;
        IsCloudTableSizesLoading = true;
        try
        {
            CloudTableSizes = await _cloud.FetchCloudTableSizesAsync(_config, SnapshotLifeToken());
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { HandleCloudOrGeneralError(ex); }
        finally { IsCloudTableSizesLoading = false; }
    }

    [RelayCommand]
    public async Task RefreshVrchatOnlineStatsAsync()
    {
        if (!_config.IsConfigured || !IsCloudAuthenticated) return;
        try
        {
            var (visits, instances, warning) = await _cloud.FetchVrchatVisitsAndInstancesAsync(_config, SnapshotLifeToken());
            if (visits.HasValue || instances.HasValue)
            {
                string baseText = $"在线用户：{(visits.HasValue ? visits.Value.ToString("N0") : "—")} 人 · 活跃实例：{(instances.HasValue ? instances.Value.ToString("N0") : "—")} 个";
                VrchatOnlineStatsText = string.IsNullOrWhiteSpace(warning) ? baseText : $"{baseText}（部分异常：{warning}）";
            }
            else
            {
                VrchatOnlineStatsText = string.IsNullOrWhiteSpace(warning)
                    ? "暂未获取到在线人数统计"
                    : $"拉取失败：{warning}";
            }
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { VrchatOnlineStatsText = $"刷新失败：{FormatFriendlyError(ex)}"; }
    }

    [RelayCommand]
    public async Task RefreshVrchatConfigJsonAsync()
    {
        if (!_config.IsConfigured || !IsCloudAuthenticated) return;
        try
        {
            CloudVrchatConfigJsonText = await _cloud.FetchVrchatConfigJsonAsync(_config, SnapshotLifeToken());
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (Exception ex) { CloudVrchatConfigJsonText = $"拉取失败：{FormatFriendlyError(ex)}"; }
    }

    [RelayCommand]
    public void ClearVrchatConfigJson()
    {
        CloudVrchatConfigJsonText = string.Empty;
    }

    internal void OnCloudSettingsTabActivated(string tab)
    {
        string normalized = (tab ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized != "security")
        {
            ClearSensitiveSecurityState();
        }
        else
        {
            MysqlPasswordInput = string.Empty;
            B2SecretAccessKeyInput = string.Empty;
            YouTubeApiKeyInput = string.Empty;
        }
        if (normalized == "advanced")
        {
            RefreshSwrCacheStats();
        }
        if (!_config.IsConfigured || !IsCloudAuthenticated) return;
        switch (normalized)
        {
            case "security":
                _ = LoadCloudSecurityStatusAsync();
                break;
            case "desktop_migration":
                _ = LoadCloudMigrationStateAsync();
                break;
            case "storage":
                _ = LoadCloudStorageDetailsAsync();
                break;
            case "integrations":
                _ = EnsureCloudTranslationApiLoadedAsync();
                break;
            case "advanced":
                _ = RefreshCloudTableSizesAsync();
                break;
        }
    }

    // --- Disk SWR Cache Hydration & Invalidation Helpers ---

    private sealed class SwrFeedPageSnapshot
    {
        public bool HasMore { get; set; }
        public List<FeedEntryItem> Rows { get; set; } = new();
    }

    private sealed class SwrGameLogTableSnapshot
    {
        public bool HasMore { get; set; }
        public List<GameLogRowItem> Rows { get; set; } = new();
    }

    private sealed class SwrGameLogSessionsSnapshot
    {
        public bool HasMore { get; set; }
        public long OldestLocationId { get; set; }
        public List<Services.Batch1ImageProcessor.GameLogLocationSegmentRaw> Locations { get; set; } = new();
        public List<Services.Batch1ImageProcessor.GameLogSessionRawEvent> Events { get; set; } = new();
    }

    private sealed class SwrFavoritesOnlineSnapshot
    {
        public List<FavoriteGroupSummary> Groups { get; set; } = new();
        public List<FavoriteCardItem> Items { get; set; } = new();
    }

    public sealed class SwrChatMessagesSnapshot
    {
        public bool HasMore { get; set; }
        public string NextBefore { get; set; } = string.Empty;
        public string NextBeforeId { get; set; } = string.Empty;
        public List<OscChatMessageItem> Messages { get; set; } = new();
    }

    /// <summary>
    /// 0ms synchronous hydration on app launch / account login from per-(origin, account) disk SWR cache.
    /// Populates user memos, full friends roster, and cloud presence immediately before network roundtrips return.
    /// </summary>
    public bool HydrateStartupFromSwrCache()
    {
        string scope = CurrentSwrScopeKey;
        if (string.IsNullOrEmpty(scope)) return false;

        bool hydratedAny = false;
        if (_swrCache.TryRead<Dictionary<string, string>>(scope, "user_memos", out var cachedMemos, out _) &&
            cachedMemos != null && cachedMemos.Count > 0)
        {
            _userMemos = new Dictionary<string, string>(cachedMemos, StringComparer.OrdinalIgnoreCase);
            hydratedAny = true;
        }

        if (_swrCache.TryRead<List<FriendItem>>(scope, "friends_full", out var cachedFriends, out _) &&
            cachedFriends != null && cachedFriends.Count > 0)
        {
            MergeFriendsList(cachedFriends);
            hydratedAny = true;
        }

        if (_swrCache.TryRead<CloudPresenceSnapshot>(scope, "cloud_presence", out var cachedPresence, out _) &&
            cachedPresence != null)
        {
            ApplyCloudPresenceSnapshot(cachedPresence, mergeConfigs: false);
            hydratedAny = true;
        }

        RefreshSwrCacheStats();
        return hydratedAny;
    }

    internal void InvalidateSwrCacheKey(string cacheKey)
    {
        string scope = CurrentSwrScopeKey;
        if (string.IsNullOrEmpty(scope)) return;
        _swrCache.Invalidate(scope, cacheKey);
        RefreshSwrCacheStats();
    }

    internal void InvalidateSwrCachePrefix(string keyPrefix)
    {
        string scope = CurrentSwrScopeKey;
        if (string.IsNullOrEmpty(scope)) return;
        _swrCache.InvalidateByPrefix(scope, keyPrefix);
        RefreshSwrCacheStats();
    }

    private static string SanitizeUnsignedIntDigits(string? raw, int maxLen)
    {
        if (string.IsNullOrEmpty(raw) || maxLen <= 0) return string.Empty;
        Span<char> buffer = stackalloc char[Math.Min(raw.Length, maxLen)];
        int written = 0;
        for (int i = 0; i < raw.Length && written < maxLen; i++)
        {
            char c = raw[i];
            if (c >= '0' && c <= '9')
            {
                buffer[written++] = c;
            }
        }
        return written == 0 ? string.Empty : new string(buffer[..written]);
    }

    private static string SanitizeUnitIntervalDecimal(string? raw, int maxLen = 4)
    {
        if (string.IsNullOrEmpty(raw) || maxLen <= 0) return string.Empty;
        Span<char> buffer = stackalloc char[Math.Min(raw.Length, maxLen)];
        int written = 0;
        bool seenDot = false;
        int fracDigits = 0;
        for (int i = 0; i < raw.Length && written < maxLen; i++)
        {
            char c = raw[i];
            if (c >= '0' && c <= '9')
            {
                if (seenDot)
                {
                    if (fracDigits >= 2) continue;
                    fracDigits++;
                }
                buffer[written++] = c;
            }
            else if (c == '.' && !seenDot)
            {
                seenDot = true;
                buffer[written++] = c;
            }
        }
        return written == 0 ? string.Empty : new string(buffer[..written]);
    }

    private void SyncNumericText(ref string field, string value, string propertyName)
    {
        if (!string.Equals(field, value, StringComparison.Ordinal))
        {
            field = value;
            OnPropertyChanged(propertyName);
        }
    }

    public static string SanitizeNumericSettingByTag(string? tag, string? raw) => tag switch
    {
        nameof(ProfileBackgroundOpacity) => SanitizeUnitIntervalDecimal(raw, 4),
        nameof(RecentActionCooldownMinutes) => SanitizeUnsignedIntDigits(raw, 4),
        nameof(AutoStatusPlayerThreshold) => SanitizeUnsignedIntDigits(raw, 2),
        nameof(CloudTwoFactorTrustDays) => SanitizeUnsignedIntDigits(raw, 2),
        nameof(CloudStaticPasscodeTrustDays) => SanitizeUnsignedIntDigits(raw, 2),
        nameof(CloudMigrationConcurrency) => SanitizeUnsignedIntDigits(raw, 2),
        nameof(B2ThresholdGb) => SanitizeUnsignedIntDigits(raw, 2),
        _ => raw ?? string.Empty
    };

    public string GetNumericSettingTextByTag(string? tag) => tag switch
    {
        nameof(ProfileBackgroundOpacity) => ProfileBackgroundOpacityText,
        nameof(RecentActionCooldownMinutes) => RecentActionCooldownMinutesText,
        nameof(AutoStatusPlayerThreshold) => AutoStatusPlayerThresholdText,
        nameof(CloudTwoFactorTrustDays) => CloudTwoFactorTrustDaysText,
        nameof(CloudStaticPasscodeTrustDays) => CloudStaticPasscodeTrustDaysText,
        nameof(CloudMigrationConcurrency) => CloudMigrationConcurrencyText,
        nameof(B2ThresholdGb) => B2ThresholdGbText,
        _ => string.Empty
    };

    public void CommitNumericSettingByTag(string? tag)
    {
        switch (tag)
        {
            case nameof(ProfileBackgroundOpacity):
                CommitProfileBackgroundOpacityText();
                break;
            case nameof(RecentActionCooldownMinutes):
                CommitRecentActionCooldownMinutesText();
                break;
            case nameof(AutoStatusPlayerThreshold):
                CommitAutoStatusPlayerThresholdText();
                break;
            case nameof(CloudTwoFactorTrustDays):
                CommitCloudTwoFactorTrustDaysText();
                break;
            case nameof(CloudStaticPasscodeTrustDays):
                CommitCloudStaticPasscodeTrustDaysText();
                break;
            case nameof(CloudMigrationConcurrency):
                CommitCloudMigrationConcurrencyText();
                break;
            case nameof(B2ThresholdGb):
                CommitB2ThresholdGbText();
                break;
        }
    }

    public void CommitPendingNumericSettings()
    {
        CommitProfileBackgroundOpacityText();
        CommitRecentActionCooldownMinutesText();
        SyncAutoStatusPlayerThresholdText();
    }

    public static void ApplyNumericTextBoxSanitize(Avalonia.Controls.TextBox tb, string tag, ref bool syncing)
    {
        if (syncing) return;
        string raw = tb.Text ?? string.Empty;
        string clean = SanitizeNumericSettingByTag(tag, raw);
        if (!string.Equals(raw, clean, StringComparison.Ordinal))
        {
            syncing = true;
            try
            {
                int prevCaret = tb.CaretIndex;
                tb.SetCurrentValue(Avalonia.Controls.TextBox.TextProperty, clean);
                tb.CaretIndex = Math.Clamp(prevCaret - (raw.Length - clean.Length), 0, clean.Length);
            }
            finally
            {
                syncing = false;
            }
        }
    }

    public static void CommitAndSyncNumericTextBox(Avalonia.Controls.TextBox tb, MainViewModel vm, string tag, ref bool syncing)
    {
        vm.CommitNumericSettingByTag(tag);
        string committed = vm.GetNumericSettingTextByTag(tag);
        if (!string.Equals(tb.Text ?? string.Empty, committed, StringComparison.Ordinal))
        {
            syncing = true;
            try
            {
                tb.SetCurrentValue(Avalonia.Controls.TextBox.TextProperty, committed);
                tb.CaretIndex = committed.Length;
            }
            finally
            {
                syncing = false;
            }
        }
    }
}
