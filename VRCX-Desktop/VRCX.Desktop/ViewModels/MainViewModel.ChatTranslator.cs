using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VRCX.Agent.Core;
using VRCX.Desktop.Models;
using VRCX.Desktop.Services;
using VRCX.Desktop.Shared;

namespace VRCX.Desktop.ViewModels;

/// <summary>
/// 1:1 Web `ChatTranslator.vue` & `TranslationApiDialog.vue` state machine, cloud config queue,
/// keyset-paginated DB_CHAT sync, Workers AI quota ring, typing indicator, and unified 3-provider translation.
/// </summary>
public sealed partial class MainViewModel
{
    private const int ChatMessagesPageSize = 20;

    public event Action? RequestScrollChatToBottom;
    public event Action? RequestOpenTranslationApiDialog;
    public event Action? RequestOpenCloudOscSettingsDialog;

    public ObservableCollection<OscChatMessageItem> OscMessages { get; } = new();
    public ObservableCollection<ChatAgentDeviceItem> ChatAgentDevices { get; } = new();

    public IReadOnlyList<string> ChatQuickPhrases { get; } = new[]
    {
        "你好！很高兴认识你！",
        "稍等我一下，马上回来。",
        "不好意思，刚刚没听清，能再说一遍吗？",
        "非常感谢！"
    };

    // --- Cloud-Managed Chat & OSC Config (1:1 DB_CHAT `cloud_chat_config`) ---
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChatOscPaused))]
    private bool _oscEnabled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOscPortConflict))]
    [NotifyPropertyChangedFor(nameof(OscRelayStatusBadgeText))]
    [NotifyPropertyChangedFor(nameof(ChatAgentStatusLabel))]
    private int _oscSendPort = Batch1ImageProcessor.DefaultOscSendPort;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOscPortConflict))]
    [NotifyPropertyChangedFor(nameof(OscRelayStatusBadgeText))]
    private bool _oscListenEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOscPortConflict))]
    [NotifyPropertyChangedFor(nameof(OscRelayStatusBadgeText))]
    private int _oscListenPort = Batch1ImageProcessor.DefaultOscListenPort;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOscPortConflict))]
    [NotifyPropertyChangedFor(nameof(OscRelayStatusBadgeText))]
    private bool _oscForwardToVrchat = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShouldTranslateOnSend))]
    [NotifyPropertyChangedFor(nameof(ChatSendButtonText))]
    [NotifyPropertyChangedFor(nameof(ShowChatUnconfiguredFallback))]
    private bool _oscAutoTranslate; // 1:1 Web default OFF (`translateEnabled: false`)

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSwapOscLanguages))]
    private string _oscSourceLang = "auto";

    [ObservableProperty] private string _oscTargetLang = "en";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShouldTranslateOnSend))]
    [NotifyPropertyChangedFor(nameof(ChatSendButtonText))]
    private string _oscDisplayFormat = "translated_and_source";

    [ObservableProperty] private bool _oscImmediate = true;
    [ObservableProperty] private bool _oscPlaySfx = true;
    [ObservableProperty] private bool _oscSyncTyping;
    [ObservableProperty] private bool _oscAutoTranslateDesktop;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveChatDevice))]
    [NotifyPropertyChangedFor(nameof(HasRealtimeChatDevice))]
    [NotifyPropertyChangedFor(nameof(HasOnlineChatDevice))]
    [NotifyPropertyChangedFor(nameof(ChatAgentStatusLabel))]
    [NotifyPropertyChangedFor(nameof(ChatAgentDotColorHex))]
    [NotifyPropertyChangedFor(nameof(ChatAgentPillBgHex))]
    [NotifyPropertyChangedFor(nameof(ChatAgentPillBorderHex))]
    [NotifyPropertyChangedFor(nameof(ChatAgentPillFgHex))]
    [NotifyPropertyChangedFor(nameof(ShowChatVrcRunningBadge))]
    [NotifyPropertyChangedFor(nameof(OscRelayStatusBadgeText))]
    [NotifyPropertyChangedFor(nameof(ChatActiveDeviceListenError))]
    [NotifyPropertyChangedFor(nameof(ChatActiveDeviceListenErrorDisplay))]
    [NotifyPropertyChangedFor(nameof(HasChatActiveDeviceListenError))]
    private string _oscTargetDeviceId = string.Empty;

    // --- Cloud Translation API Config (1:1 Web `TranslationApiDialog.vue` & `vrcx_config`) ---
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTranslationApiConfigured))]
    [NotifyPropertyChangedFor(nameof(ShouldTranslateOnSend))]
    [NotifyPropertyChangedFor(nameof(ShowChatUnconfiguredFallback))]
    [NotifyPropertyChangedFor(nameof(ChatTranslationEngineLabel))]
    [NotifyPropertyChangedFor(nameof(ChatSendButtonText))]
    [NotifyPropertyChangedFor(nameof(ShowWorkersAiQuotaRing))]
    [NotifyPropertyChangedFor(nameof(WorkersAiEstimatedRemainingMsgsText))]
    [NotifyPropertyChangedFor(nameof(SettingsTranslationApiEnabled))]
    private CloudTranslationApiConfigDto _cloudTranslationApi = new();

    // --- Live Chat Feed, Composer, Preview & Workers AI Quota State ---
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OscCounterText))]
    [NotifyPropertyChangedFor(nameof(IsOscDraftTruncated))]
    [NotifyPropertyChangedFor(nameof(CanSendOscMessage))]
    [NotifyPropertyChangedFor(nameof(CanPreviewOscTranslation))]
    private string _oscInputText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OscPreviewCounterText))]
    [NotifyPropertyChangedFor(nameof(IsOscPreviewTruncated))]
    [NotifyPropertyChangedFor(nameof(CanSendOscPreview))]
    private string _oscPreviewText = string.Empty;

    [ObservableProperty] private string _oscPreviewTranslatedOnly = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendOscPreview))]
    private bool _isOscPreviewVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowChatEmptyState))]
    [NotifyPropertyChangedFor(nameof(ShowChatHistorySentinel))]
    private bool _isChatLoadingMessages;

    [ObservableProperty] private bool _isChatLoadingMore;
    [ObservableProperty] private bool _hasMoreChatMessages;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanClearChatHistory))]
    private bool _isChatClearingHistory;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendOscMessage))]
    [NotifyPropertyChangedFor(nameof(CanPreviewOscTranslation))]
    private bool _isChatTranslatingDraft;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendOscMessage))]
    [NotifyPropertyChangedFor(nameof(CanPreviewOscTranslation))]
    [NotifyPropertyChangedFor(nameof(CanSendOscPreview))]
    private bool _isChatSending;

    [ObservableProperty] private bool _isChatDbDedicated = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WorkersAiQuotaRemainingPercent))]
    [NotifyPropertyChangedFor(nameof(WorkersAiQuotaPercentText))]
    [NotifyPropertyChangedFor(nameof(WorkersAiQuotaSweepAngle))]
    [NotifyPropertyChangedFor(nameof(WorkersAiQuotaToneColorHex))]
    [NotifyPropertyChangedFor(nameof(WorkersAiQuotaPillBgHex))]
    [NotifyPropertyChangedFor(nameof(WorkersAiQuotaPillBorderHex))]
    [NotifyPropertyChangedFor(nameof(WorkersAiQuotaDailyText))]
    [NotifyPropertyChangedFor(nameof(WorkersAiQuotaUsedText))]
    [NotifyPropertyChangedFor(nameof(WorkersAiQuotaRemainingText))]
    [NotifyPropertyChangedFor(nameof(WorkersAiEstimatedRemainingMsgsText))]
    [NotifyPropertyChangedFor(nameof(WorkersAiQuotaCallsMetaText))]
    private WorkersAiDailyQuotaDto _workersAiQuota = new();

    private string _chatNextBefore = string.Empty;
    private string _chatNextBeforeId = string.Empty;
    private string _lastCloudTargetDeviceId = string.Empty;
    private bool _isApplyingCloudChatConfig;
    private int _chatConfigSaveGeneration;
    private bool _chatConfigSaveInFlight;
    private bool _chatConfigSavePending;
    private DateTimeOffset _suppressRemoteChatConfigUntilUtc = DateTimeOffset.MinValue;
    private readonly HashSet<string> _autoTranslatedChatIds = new(StringComparer.Ordinal);
    private bool _isChatTypingActive;
    private DateTimeOffset _lastChatTypingSentUtc = DateTimeOffset.MinValue;
    private CancellationTokenSource? _chatTypingResetCts;
    private bool _chatHasLoadedOnce;
    private bool _hasLoadedCloudTranslationApi;
    private DispatcherTimer? _chatPollTimer;
    private EventHandler? _chatPollTickHandler;

    // Test seams for deterministic runtime routing verification without real UDP sockets
    internal Func<string, bool, bool, int, Task<bool>>? LocalOscChatboxSenderOverride { get; set; }
    internal Func<bool, int, Task<bool>>? LocalOscTypingSenderOverride { get; set; }

    public sealed record OscSendRouteDecision(
        bool UseLocalDirectIp,
        string CloudTargetDeviceId,
        string RouteDisplayLabel,
        bool IsExplicitRemoteDevice);

    // --- Computed UI Bindings (1:1 ChatTranslator.vue) ---
    public bool HasOscMessages => OscMessages.Count > 0;
    public bool ShowChatEmptyState => OscMessages.Count == 0 && !IsChatLoadingMessages;
    public bool ShowChatHistorySentinel => OscMessages.Count > 0;
    public bool CanClearChatHistory => OscMessages.Count > 0 && !IsChatClearingHistory;
    public bool CanSwapOscLanguages => !string.Equals(OscSourceLang, "auto", StringComparison.OrdinalIgnoreCase);
    public bool IsChatOscPaused => !OscEnabled;
    public bool HasOscPortConflict => Batch1ImageProcessor.HasOscPortConflict(OscListenEnabled, OscForwardToVrchat, OscListenPort, OscSendPort);

    private HashSet<string> ResolveLocalDeviceIds()
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(_config.DeviceId))
        {
            ids.Add(_config.DeviceId.Trim());
        }
        try
        {
            string derived = HmacSigner.ResolveDeviceId(_config.ToAgentConfig());
            if (!string.IsNullOrWhiteSpace(derived)) ids.Add(derived.Trim());
        }
        catch { /* ignore */ }

        if (!string.IsNullOrWhiteSpace(_cachedPluginStatusDeviceId))
        {
            ids.Add(_cachedPluginStatusDeviceId.Trim());
        }
        if (DesktopConfigStore.TryReadStandaloneAgentSummary(out string agentUrl, out string agentDeviceId) &&
            !string.IsNullOrWhiteSpace(agentDeviceId))
        {
            bool sameOrigin = string.IsNullOrWhiteSpace(agentUrl) ||
                              string.IsNullOrWhiteSpace(_config.CloudUrl) ||
                              HmacSigner.IsSameCloudOrigin(agentUrl, _config.CloudUrl);
            if (sameOrigin)
            {
                ids.Add(agentDeviceId.Trim());
            }
        }
        return ids;
    }

    private string _cachedPluginStatusDeviceId = string.Empty;

    internal bool IsLocalChatDevice(string? deviceId, ChatAgentDeviceItem? item = null)
    {
        string trimmed = (deviceId ?? string.Empty).Trim();
        if (string.Equals(trimmed, ChatAgentDeviceItem.LocalDirectVirtualId, StringComparison.Ordinal))
        {
            return true;
        }
        if (!string.IsNullOrEmpty(trimmed) && ResolveLocalDeviceIds().Contains(trimmed))
        {
            return true;
        }
        if (item != null)
        {
            if (item.IsLocalMachine || item.IsLocalDirectOption) return true;
            if (!string.IsNullOrWhiteSpace(item.MachineName) &&
                string.Equals(item.MachineName.Trim(), Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Resolves whether desktop OSC chatbox / typing should transmit directly to loopback `127.0.0.1:{sendPort}`
    /// (storing cloud history with `sendToVrc: false`) OR relay through Cloud Worker to a remote PC:
    /// - Explicit `__local__` or selecting a local PC deviceId -> ALWAYS direct loopback `127.0.0.1`.
    /// - Explicit remote PC deviceId -> ALWAYS Cloud Worker relay (NEVER local UDP).
    /// - Auto (`""`) -> direct loopback if local VRChat is running OR auto-selected online device is this PC;
    ///   otherwise Cloud Worker relay to the online remote PC.
    /// </summary>
    internal OscSendRouteDecision ResolveEffectiveOscSendRoute()
    {
        int sendPort = Batch1ImageProcessor.NormalizeOscPort(OscSendPort, Batch1ImageProcessor.DefaultOscSendPort);
        string selected = (OscTargetDeviceId ?? string.Empty).Trim();

        if (string.Equals(selected, ChatAgentDeviceItem.LocalDirectVirtualId, StringComparison.Ordinal))
        {
            string localId = ResolveLocalDeviceIds().FirstOrDefault() ?? string.Empty;
            return new OscSendRouteDecision(
                UseLocalDirectIp: true,
                CloudTargetDeviceId: localId,
                RouteDisplayLabel: $"本机直连 · 127.0.0.1:{sendPort}",
                IsExplicitRemoteDevice: false);
        }

        if (!string.IsNullOrEmpty(selected))
        {
            ChatAgentDeviceItem? match = ChatAgentDevices.FirstOrDefault(d =>
                string.Equals(d.DeviceId, selected, StringComparison.Ordinal));
            if (IsLocalChatDevice(selected, match))
            {
                return new OscSendRouteDecision(
                    UseLocalDirectIp: true,
                    CloudTargetDeviceId: selected,
                    RouteDisplayLabel: $"本机直连 · 127.0.0.1:{sendPort}",
                    IsExplicitRemoteDevice: false);
            }
            string remoteName = string.IsNullOrWhiteSpace(match?.DeviceName) ? selected : match!.DeviceName;
            return new OscSendRouteDecision(
                UseLocalDirectIp: false,
                CloudTargetDeviceId: selected,
                RouteDisplayLabel: $"云端异地 · {remoteName}",
                IsExplicitRemoteDevice: true);
        }

        // Auto mode (""): prefer local loopback when VRChat runs on this PC or the auto-selected device is this PC.
        ChatAgentDeviceItem? autoDevice = ActiveChatDevice;
        if (_localVrcRunning || (autoDevice != null && IsLocalChatDevice(autoDevice.DeviceId, autoDevice)))
        {
            string localId = autoDevice != null && IsLocalChatDevice(autoDevice.DeviceId, autoDevice)
                ? autoDevice.DeviceId
                : (ResolveLocalDeviceIds().FirstOrDefault() ?? string.Empty);
            return new OscSendRouteDecision(
                UseLocalDirectIp: true,
                CloudTargetDeviceId: localId,
                RouteDisplayLabel: $"本机直连 · 127.0.0.1:{sendPort}",
                IsExplicitRemoteDevice: false);
        }

        if (autoDevice != null &&
            !string.IsNullOrWhiteSpace(autoDevice.DeviceId) &&
            (autoDevice.Online || autoDevice.RealtimeConnected))
        {
            return new OscSendRouteDecision(
                UseLocalDirectIp: false,
                CloudTargetDeviceId: autoDevice.DeviceId,
                RouteDisplayLabel: $"云端异地 · {autoDevice.DeviceName}",
                IsExplicitRemoteDevice: false);
        }

        // Fallback when no remote companion is online at all: use local direct loopback on desktop.
        return new OscSendRouteDecision(
            UseLocalDirectIp: true,
            CloudTargetDeviceId: string.Empty,
            RouteDisplayLabel: $"本机直连 · 127.0.0.1:{sendPort}",
            IsExplicitRemoteDevice: false);
    }

    public ChatAgentDeviceItem? ActiveChatDevice
    {
        get
        {
            if (string.Equals(OscTargetDeviceId, ChatAgentDeviceItem.LocalDirectVirtualId, StringComparison.Ordinal))
            {
                return ChatAgentDevices.FirstOrDefault(d => !d.IsLocalDirectOption && !string.IsNullOrEmpty(d.DeviceId) && d.IsLocalMachine);
            }
            if (!string.IsNullOrWhiteSpace(OscTargetDeviceId))
            {
                return ChatAgentDevices.FirstOrDefault(d =>
                    !d.IsLocalDirectOption &&
                    !string.IsNullOrEmpty(d.DeviceId) &&
                    string.Equals(d.DeviceId, OscTargetDeviceId, StringComparison.Ordinal));
            }
            return ChatAgentDevices.FirstOrDefault(d => !d.IsLocalDirectOption && !string.IsNullOrEmpty(d.DeviceId) && d.RealtimeConnected)
                ?? ChatAgentDevices.FirstOrDefault(d => !d.IsLocalDirectOption && !string.IsNullOrEmpty(d.DeviceId) && d.Online)
                ?? ChatAgentDevices.FirstOrDefault(d => !d.IsLocalDirectOption && !string.IsNullOrEmpty(d.DeviceId));
        }
    }

    public bool HasRealtimeChatDevice => ActiveChatDevice?.RealtimeConnected == true;
    public bool HasOnlineChatDevice => ActiveChatDevice is { RealtimeConnected: true } or { Online: true };
    public bool ShowChatVrcRunningBadge => ActiveChatDevice?.VrcRunning == true || VrcRunning;

    public string ChatAgentStatusLabel
    {
        get
        {
            OscSendRouteDecision route = ResolveEffectiveOscSendRoute();
            if (route.UseLocalDirectIp)
            {
                return route.RouteDisplayLabel;
            }
            string name = string.IsNullOrWhiteSpace(ActiveChatDevice?.DeviceName) ? "异地电脑" : ActiveChatDevice!.DeviceName;
            if (HasRealtimeChatDevice) return $"云端实时直推 · {name}";
            if (HasOnlineChatDevice) return $"云端伴侣在线 · {name}";
            return $"异地伴侣离线 · {name}";
        }
    }

    public string ChatAgentDotColorHex
    {
        get
        {
            OscSendRouteDecision route = ResolveEffectiveOscSendRoute();
            if (route.UseLocalDirectIp) return "#10B981";
            return HasRealtimeChatDevice ? "#10B981" : (HasOnlineChatDevice ? "#0EA5E9" : "#F59E0B");
        }
    }

    public string ChatAgentPillBgHex
    {
        get
        {
            OscSendRouteDecision route = ResolveEffectiveOscSendRoute();
            if (route.UseLocalDirectIp) return "#1A10B981";
            return HasRealtimeChatDevice ? "#1A10B981" : (HasOnlineChatDevice ? "#1A0EA5E9" : "#1AF59E0B");
        }
    }

    public string ChatAgentPillBorderHex
    {
        get
        {
            OscSendRouteDecision route = ResolveEffectiveOscSendRoute();
            if (route.UseLocalDirectIp) return "#6610B981";
            return HasRealtimeChatDevice ? "#6610B981" : (HasOnlineChatDevice ? "#660EA5E9" : "#66F59E0B");
        }
    }

    public string ChatAgentPillFgHex
    {
        get
        {
            OscSendRouteDecision route = ResolveEffectiveOscSendRoute();
            if (route.UseLocalDirectIp) return "#10B981";
            return HasRealtimeChatDevice ? "#10B981" : (HasOnlineChatDevice ? "#0EA5E9" : "#D97706");
        }
    }

    public string OscRelayStatusBadgeText
    {
        get
        {
            if (ActiveChatDevice?.Osc?.ListenEnabled == true)
            {
                return ActiveChatDevice.Osc.ForwardToVrchat
                    ? $"127.0.0.1:{ActiveChatDevice.Osc.ListenPort} → {ActiveChatDevice.Osc.SendPort}"
                    : $"127.0.0.1:{ActiveChatDevice.Osc.ListenPort}";
            }
            return OscListenEnabled ? "等待伴侣上线同步…" : "未开启";
        }
    }

    public string ChatActiveDeviceListenError => ActiveChatDevice?.Osc?.ListenError ?? string.Empty;
    public string ChatActiveDeviceListenErrorDisplay => string.IsNullOrWhiteSpace(ChatActiveDeviceListenError)
        ? string.Empty
        : $"伴侣端端口异常：{ChatActiveDeviceListenError}";
    public bool HasChatActiveDeviceListenError => !string.IsNullOrWhiteSpace(ChatActiveDeviceListenError);

    public bool IsTranslationApiConfigured
    {
        get
        {
            if (CloudTranslationApi == null || !CloudTranslationApi.TranslationApiEnabled) return false;
            string type = (CloudTranslationApi.TranslationApiType ?? "cloudflare").Trim().ToLowerInvariant();
            if (type == "cloudflare") return _config.IsConfigured || IsCloudAuthenticated;
            if (type == "openai")
            {
                return !string.IsNullOrWhiteSpace(CloudTranslationApi.TranslationApiEndpoint) &&
                       !string.IsNullOrWhiteSpace(CloudTranslationApi.TranslationApiModel);
            }
            return !string.IsNullOrWhiteSpace(CloudTranslationApi.TranslationGoogleApiKey);
        }
    }

    public void NotifyChatTranslationApiDerivedProperties()
    {
        OnPropertyChanged(nameof(IsTranslationApiConfigured));
        OnPropertyChanged(nameof(ShouldTranslateOnSend));
        OnPropertyChanged(nameof(ShowChatUnconfiguredFallback));
        OnPropertyChanged(nameof(ChatTranslationEngineLabel));
        OnPropertyChanged(nameof(ChatSendButtonText));
        OnPropertyChanged(nameof(ShowWorkersAiQuotaRing));
        OnPropertyChanged(nameof(WorkersAiEstimatedRemainingMsgsText));
    }

    public bool ShouldTranslateOnSend =>
        OscAutoTranslate &&
        !string.Equals(Batch1ImageProcessor.NormalizeChatDisplayMode(OscDisplayFormat), "source_only", StringComparison.Ordinal) &&
        IsTranslationApiConfigured;

    public bool ShowChatUnconfiguredFallback => OscAutoTranslate && !IsTranslationApiConfigured;

    public string ChatTranslationEngineLabel
    {
        get
        {
            if (CloudTranslationApi == null || !CloudTranslationApi.TranslationApiEnabled)
                return "翻译引擎：未开启";
            string type = (CloudTranslationApi.TranslationApiType ?? "cloudflare").Trim().ToLowerInvariant();
            if (type == "cloudflare")
            {
                string fullModel = string.IsNullOrWhiteSpace(CloudTranslationApi.TranslationCloudflareModel)
                    ? Batch1ImageProcessor.DefaultCloudflareAiModel
                    : CloudTranslationApi.TranslationCloudflareModel.Trim();
                int slash = fullModel.LastIndexOf('/');
                string shortName = slash >= 0 && slash + 1 < fullModel.Length ? fullModel[(slash + 1)..] : fullModel;
                return $"Workers AI · {shortName}";
            }
            if (type == "openai")
            {
                string m = string.IsNullOrWhiteSpace(CloudTranslationApi.TranslationApiModel) ? "?" : CloudTranslationApi.TranslationApiModel.Trim();
                return $"OpenAI · {m}";
            }
            return "Google Translate";
        }
    }

    public string ChatSendButtonText => ShouldTranslateOnSend ? "翻译并发送到 VRChat" : "发送到 VRChat";

    public string OscCounterText
    {
        get
        {
            var m = Batch1ImageProcessor.SanitizeOscChatboxText(OscInputText);
            return $"{m.CharCount} / {Batch1ImageProcessor.VrcOscMaxChars} 字符 · {m.LineCount} / {Batch1ImageProcessor.VrcOscMaxLines} 行";
        }
    }

    public bool IsOscDraftTruncated => Batch1ImageProcessor.SanitizeOscChatboxText(OscInputText).Truncated;

    public string OscPreviewCounterText
    {
        get
        {
            var m = Batch1ImageProcessor.SanitizeOscChatboxText(OscPreviewText);
            return $"{m.CharCount} / {Batch1ImageProcessor.VrcOscMaxChars} 字符 · {m.LineCount} / {Batch1ImageProcessor.VrcOscMaxLines} 行";
        }
    }

    public bool IsOscPreviewTruncated => Batch1ImageProcessor.SanitizeOscChatboxText(OscPreviewText).Truncated;
    public bool CanSendOscMessage => !IsChatSending && !IsChatTranslatingDraft && !string.IsNullOrWhiteSpace(OscInputText);
    public bool CanPreviewOscTranslation => !IsChatSending && !IsChatTranslatingDraft && !string.IsNullOrWhiteSpace(OscInputText);
    public bool CanSendOscPreview => !IsChatSending && !string.IsNullOrWhiteSpace(Batch1ImageProcessor.SanitizeOscChatboxText(OscPreviewText).Text);

    // --- Workers AI Daily Quota Ring Bindings ---
    public bool ShowWorkersAiQuotaRing =>
        string.Equals(CloudTranslationApi?.TranslationApiType ?? "cloudflare", "cloudflare", StringComparison.OrdinalIgnoreCase);

    public double WorkersAiQuotaRemainingPercent
    {
        get
        {
            if (WorkersAiQuota == null) return 100;
            if (WorkersAiQuota.Exhausted) return 0;
            return Math.Clamp(WorkersAiQuota.RemainingPercent, 0, 100);
        }
    }

    public string WorkersAiQuotaPercentText
    {
        get
        {
            double pct = WorkersAiQuotaRemainingPercent;
            if (pct >= 100) return "100%";
            if (pct <= 0) return "0%";
            return Math.Abs(pct - Math.Round(pct)) < 0.05
                ? $"{Math.Round(pct):0}%"
                : $"{pct:0.0}%";
        }
    }

    public double WorkersAiQuotaSweepAngle => Math.Clamp(WorkersAiQuotaRemainingPercent / 100.0 * 359.9, 0, 359.9);

    public string WorkersAiQuotaToneColorHex => WorkersAiQuotaRemainingPercent <= 10
        ? "#E11D48"
        : (WorkersAiQuotaRemainingPercent <= 30 ? "#D97706" : "#10B981");

    public string WorkersAiQuotaPillBgHex => WorkersAiQuotaRemainingPercent <= 10
        ? "#1CE11D48"
        : (WorkersAiQuotaRemainingPercent <= 30 ? "#1CD97706" : "#1A10B981");

    public string WorkersAiQuotaPillBorderHex => WorkersAiQuotaRemainingPercent <= 10
        ? "#70E11D48"
        : (WorkersAiQuotaRemainingPercent <= 30 ? "#70D97706" : "#6610B981");

    public string WorkersAiQuotaDailyText =>
        $"{Batch1ImageProcessor.FormatWorkersAiNeurons(WorkersAiQuota?.DailyFreeNeurons ?? 10_000)} Neurons";

    public string WorkersAiQuotaUsedText =>
        $"{Batch1ImageProcessor.FormatWorkersAiNeurons(WorkersAiQuota?.UsedNeurons ?? 0)} Neurons";

    public string WorkersAiQuotaRemainingText =>
        $"{Batch1ImageProcessor.FormatWorkersAiNeurons(WorkersAiQuota?.RemainingNeurons ?? 10_000)} Neurons";

    public string WorkersAiEstimatedRemainingMsgsText
    {
        get
        {
            string model = string.IsNullOrWhiteSpace(CloudTranslationApi?.TranslationCloudflareModel)
                ? Batch1ImageProcessor.DefaultCloudflareAiModel
                : CloudTranslationApi!.TranslationCloudflareModel;
            double perMsg = Batch1ImageProcessor.ResolveCloudflareNeuronsPerMsg(model);
            double remaining = WorkersAiQuota?.Exhausted == true ? 0 : Math.Max(0, WorkersAiQuota?.RemainingNeurons ?? 10_000);
            long est = perMsg > 0 ? Math.Max(0, (long)Math.Floor(remaining / perMsg)) : 0;
            return $"约 {est.ToString("N0", CultureInfo.InvariantCulture)} 句";
        }
    }

    public string WorkersAiQuotaCallsMetaText =>
        $"今日调用 {(WorkersAiQuota?.RequestsToday ?? 0).ToString("N0", CultureInfo.InvariantCulture)} 次 · 缓存省 {(WorkersAiQuota?.CachedHitsToday ?? 0).ToString("N0", CultureInfo.InvariantCulture)} 次（0 消耗）";

    // --- Property Change Hooks ---
    partial void OnOscEnabledChanged(bool value) => PersistChatCloudConfigIfUserEdit();
    partial void OnOscListenEnabledChanged(bool value) => PersistChatCloudConfigIfUserEdit();
    partial void OnOscForwardToVrchatChanged(bool value) => PersistChatCloudConfigIfUserEdit();
    partial void OnOscAutoTranslateChanged(bool value) => PersistChatCloudConfigIfUserEdit();
    partial void OnOscSourceLangChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        PersistChatCloudConfigIfUserEdit();
    }
    partial void OnOscTargetLangChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        PersistChatCloudConfigIfUserEdit();
    }
    partial void OnOscImmediateChanged(bool value) => PersistChatCloudConfigIfUserEdit();
    partial void OnOscSyncTypingChanged(bool value) => PersistChatCloudConfigIfUserEdit();
    partial void OnOscAutoTranslateDesktopChanged(bool value) => PersistChatCloudConfigIfUserEdit();
    partial void OnOscTargetDeviceIdChanged(string value)
    {
        if (_isHydratingConfig || _isApplyingCloudChatConfig) return;
        string normalized = (value ?? string.Empty).Trim();
        if (string.Equals(normalized, ChatAgentDeviceItem.LocalDirectVirtualId, StringComparison.Ordinal))
        {
            // Keep local-direct preference strictly on this desktop without overwriting Web/mobile cloud targetDeviceId.
            SaveUiPreferencesQuietly();
            return;
        }
        _lastCloudTargetDeviceId = normalized;
        PersistChatCloudConfigIfUserEdit();
    }

    partial void OnOscListenPortChanged(int value)
    {
        int clamped = Batch1ImageProcessor.NormalizeOscPort(value, Batch1ImageProcessor.DefaultOscListenPort);
        if (clamped != value)
        {
            OscListenPort = clamped;
            return;
        }
        PersistChatCloudConfigIfUserEdit();
    }

    partial void OnOscInputTextChanged(string value)
    {
        if (IsOscPreviewVisible)
        {
            ClearOscPreview();
        }
        HandleChatDraftTypingIndicator(value);
    }

    private void NotifyChatOscCollectionsState()
    {
        OnPropertyChanged(nameof(HasOscMessages));
        OnPropertyChanged(nameof(ShowChatEmptyState));
        OnPropertyChanged(nameof(ShowChatHistorySentinel));
        OnPropertyChanged(nameof(CanClearChatHistory));
    }

    private void NotifyChatDeviceDerivedProperties()
    {
        OnPropertyChanged(nameof(ActiveChatDevice));
        OnPropertyChanged(nameof(HasRealtimeChatDevice));
        OnPropertyChanged(nameof(HasOnlineChatDevice));
        OnPropertyChanged(nameof(ChatAgentStatusLabel));
        OnPropertyChanged(nameof(ChatAgentDotColorHex));
        OnPropertyChanged(nameof(ChatAgentPillBgHex));
        OnPropertyChanged(nameof(ChatAgentPillBorderHex));
        OnPropertyChanged(nameof(ChatAgentPillFgHex));
        OnPropertyChanged(nameof(ShowChatVrcRunningBadge));
        OnPropertyChanged(nameof(OscRelayStatusBadgeText));
        OnPropertyChanged(nameof(ChatActiveDeviceListenError));
        OnPropertyChanged(nameof(ChatActiveDeviceListenErrorDisplay));
        OnPropertyChanged(nameof(HasChatActiveDeviceListenError));
    }

    private void EnsureDefaultChatDeviceOption()
    {
        bool hasLocal = ChatAgentDevices.Any(d => d.IsLocalDirectOption);
        bool hasAuto = ChatAgentDevices.Any(d => string.IsNullOrEmpty(d.DeviceId));
        if (!hasAuto)
        {
            ChatAgentDevices.Insert(0, new ChatAgentDeviceItem
            {
                DeviceId = string.Empty,
                DeviceName = "自动（本机直连 / 异地走云端）"
            });
        }
        if (!hasLocal)
        {
            ChatAgentDevices.Insert(0, new ChatAgentDeviceItem
            {
                DeviceId = ChatAgentDeviceItem.LocalDirectVirtualId,
                DeviceName = "本机直连 (127.0.0.1)",
                IsLocalMachine = true,
                Online = true
            });
        }
    }

    private void ReplaceChatDevices(IEnumerable<ChatAgentDeviceItem> incoming)
    {
        string savedSelection = OscTargetDeviceId;
        HashSet<string> localIds = ResolveLocalDeviceIds();
        _isApplyingCloudChatConfig = true;
        try
        {
            ChatAgentDevices.Clear();
            ChatAgentDevices.Add(new ChatAgentDeviceItem
            {
                DeviceId = ChatAgentDeviceItem.LocalDirectVirtualId,
                DeviceName = "本机直连 (127.0.0.1)",
                IsLocalMachine = true,
                Online = true,
                VrcRunning = _localVrcRunning
            });
            ChatAgentDevices.Add(new ChatAgentDeviceItem
            {
                DeviceId = string.Empty,
                DeviceName = "自动（本机直连 / 异地走云端）"
            });
            foreach (var d in incoming)
            {
                if (!string.IsNullOrWhiteSpace(d.DeviceId))
                {
                    d.IsLocalMachine = localIds.Contains(d.DeviceId.Trim()) ||
                        (!string.IsNullOrWhiteSpace(d.MachineName) &&
                         string.Equals(d.MachineName.Trim(), Environment.MachineName, StringComparison.OrdinalIgnoreCase));
                    ChatAgentDevices.Add(d);
                }
            }
            OscTargetDeviceId = savedSelection;
        }
        finally
        {
            _isApplyingCloudChatConfig = false;
        }
        NotifyChatDeviceDerivedProperties();
        MergeChatDevicesIntoCloudPresence(ChatAgentDevices);
    }

    public void ApplyCloudChatConfig(ChatTranslatorCloudConfigDto? cfg)
    {
        if (cfg == null) return;
        _isApplyingCloudChatConfig = true;
        try
        {
            OscEnabled = cfg.OscEnabled;
            OscSendPort = Batch1ImageProcessor.NormalizeOscPort(cfg.OscSendPort, Batch1ImageProcessor.DefaultOscSendPort);
            OscListenEnabled = cfg.OscListenEnabled;
            OscListenPort = Batch1ImageProcessor.NormalizeOscPort(cfg.OscListenPort, Batch1ImageProcessor.DefaultOscListenPort);
            OscForwardToVrchat = cfg.OscForwardToVrchat;
            OscAutoTranslate = cfg.TranslateEnabled;
            OscSourceLang = string.IsNullOrWhiteSpace(cfg.SourceLang) ? "auto" : cfg.SourceLang.Trim();
            OscTargetLang = string.IsNullOrWhiteSpace(cfg.TargetLang) ? "en" : cfg.TargetLang.Trim();
            OscDisplayFormat = Batch1ImageProcessor.NormalizeChatDisplayMode(cfg.DisplayMode);
            OscImmediate = cfg.Immediate;
            OscPlaySfx = cfg.PlaySfx;
            OscSyncTyping = cfg.SyncTyping;
            OscAutoTranslateDesktop = cfg.AutoTranslateDesktop;
            _lastCloudTargetDeviceId = cfg.TargetDeviceId ?? string.Empty;
            if (!string.Equals(_config.OscSendTargetOverride?.Trim(), ChatAgentDeviceItem.LocalDirectVirtualId, StringComparison.Ordinal))
            {
                OscTargetDeviceId = _lastCloudTargetDeviceId;
            }
            else
            {
                OscTargetDeviceId = ChatAgentDeviceItem.LocalDirectVirtualId;
            }
        }
        finally
        {
            _isApplyingCloudChatConfig = false;
        }
        NotifyChatDeviceDerivedProperties();
    }

    private ChatTranslatorCloudConfigDto BuildCloudChatConfigSnapshot() => new()
    {
        OscEnabled = OscEnabled,
        OscSendPort = Batch1ImageProcessor.NormalizeOscPort(OscSendPort, Batch1ImageProcessor.DefaultOscSendPort),
        OscListenEnabled = OscListenEnabled,
        OscListenPort = Batch1ImageProcessor.NormalizeOscPort(OscListenPort, Batch1ImageProcessor.DefaultOscListenPort),
        OscForwardToVrchat = OscForwardToVrchat,
        TranslateEnabled = OscAutoTranslate,
        SourceLang = string.IsNullOrWhiteSpace(OscSourceLang) ? "auto" : OscSourceLang.Trim(),
        TargetLang = string.IsNullOrWhiteSpace(OscTargetLang) ? "en" : OscTargetLang.Trim(),
        DisplayMode = Batch1ImageProcessor.NormalizeChatDisplayMode(OscDisplayFormat),
        Immediate = OscImmediate,
        PlaySfx = OscPlaySfx,
        SyncTyping = OscSyncTyping,
        AutoTranslateDesktop = OscAutoTranslateDesktop,
        TargetDeviceId = string.Equals(OscTargetDeviceId, ChatAgentDeviceItem.LocalDirectVirtualId, StringComparison.Ordinal)
            ? _lastCloudTargetDeviceId
            : (OscTargetDeviceId ?? string.Empty)
    };

    private void PersistChatCloudConfigIfUserEdit()
    {
        if (_isHydratingConfig || _isApplyingCloudChatConfig) return;
        SaveUiPreferencesQuietly();
        if (!_config.IsConfigured || !IsCloudAuthenticated) return;
        _chatConfigSaveGeneration++;
        if (HasOscPortConflict)
        {
            GlobalErrorMessage = "开启转发时，监听端口不能与 VRChat 发送端口相同。";
            return;
        }
        _chatConfigSavePending = true;
        _ = DrainChatConfigSaveQueueAsync();
    }

    private async Task DrainChatConfigSaveQueueAsync()
    {
        if (_chatConfigSaveInFlight) return;
        _chatConfigSaveInFlight = true;
        try
        {
            CancellationToken ct = SnapshotLifeToken();
            while (_chatConfigSavePending && !ct.IsCancellationRequested)
            {
                _chatConfigSavePending = false;
                if (HasOscPortConflict)
                {
                    GlobalErrorMessage = "开启转发时，监听端口不能与 VRChat 发送端口相同。";
                    continue;
                }
                int gen = _chatConfigSaveGeneration;
                ChatTranslatorCloudConfigDto payload = BuildCloudChatConfigSnapshot();
                try
                {
                    var (saved, dedicated) = await _cloud.SaveChatTranslatorConfigAsync(_config, payload, ct);
                    _suppressRemoteChatConfigUntilUtc = DateTimeOffset.UtcNow.AddMilliseconds(1500);
                    IsChatDbDedicated = dedicated;
                    if (GlobalErrorMessage.Contains("监听端口不能与 VRChat 发送端口相同", StringComparison.Ordinal))
                    {
                        GlobalErrorMessage = string.Empty;
                    }
                    if (gen == _chatConfigSaveGeneration && !_chatConfigSavePending && saved != null)
                    {
                        ApplyCloudChatConfig(saved);
                    }
                }
                catch (CloudUnauthorizedException uex)
                {
                    HandleCloudUnauthorized(uex.Message);
                    return;
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    GlobalErrorMessage = $"保存云端 OSC 配置失败：{FormatFriendlyError(ex)}";
                    if (gen == _chatConfigSaveGeneration && !_chatConfigSavePending)
                    {
                        try
                        {
                            var (latest, _) = await _cloud.FetchChatTranslatorConfigAsync(_config, ct);
                            if (gen == _chatConfigSaveGeneration && !_chatConfigSavePending && latest != null)
                            {
                                ApplyCloudChatConfig(latest);
                            }
                        }
                        catch { /* ignore reconcile failure */ }
                    }
                }
            }
        }
        finally
        {
            _chatConfigSaveInFlight = false;
            if (_chatConfigSavePending && !SnapshotLifeToken().IsCancellationRequested)
            {
                _ = DrainChatConfigSaveQueueAsync();
            }
        }
    }

    public void MergeWorkersAiQuota(WorkersAiDailyQuotaDto? incoming)
    {
        if (incoming == null) return;
        // Preserve previously loaded daily request/cache counters when a 402 exhaustion fallback carries zeroes.
        if (incoming.Exhausted && incoming.RequestsToday == 0 && incoming.CachedHitsToday == 0 && WorkersAiQuota != null)
        {
            incoming.RequestsToday = WorkersAiQuota.RequestsToday;
            incoming.CachedHitsToday = WorkersAiQuota.CachedHitsToday;
            if (string.IsNullOrEmpty(incoming.UtcDate)) incoming.UtcDate = WorkersAiQuota.UtcDate;
            if (string.IsNullOrEmpty(incoming.ResetAtUtc)) incoming.ResetAtUtc = WorkersAiQuota.ResetAtUtc;
        }
        WorkersAiQuota = incoming;
    }

    private static int CompareChatMessagesAsc(OscChatMessageItem a, OscChatMessageItem b)
    {
        int cmp = string.CompareOrdinal(a.CreatedAt ?? string.Empty, b.CreatedAt ?? string.Empty);
        return cmp != 0 ? cmp : string.CompareOrdinal(a.Id ?? string.Empty, b.Id ?? string.Empty);
    }

    private void UpsertChatMessage(OscChatMessageItem incoming, bool scrollToBottom = false)
    {
        if (incoming == null || string.IsNullOrWhiteSpace(incoming.Id)) return;
        OscChatMessageItem? existing = OscMessages.FirstOrDefault(m => string.Equals(m.Id, incoming.Id, StringComparison.Ordinal));
        if (existing != null)
        {
            if (!string.IsNullOrWhiteSpace(incoming.TranslatedText)) existing.TranslatedText = incoming.TranslatedText;
            if (!string.IsNullOrWhiteSpace(incoming.SentText)) existing.SentText = incoming.SentText;
            if (!string.IsNullOrWhiteSpace(incoming.TargetLang)) existing.TargetLang = incoming.TargetLang;
            if (!string.IsNullOrWhiteSpace(incoming.Status)) existing.Status = incoming.Status;
            existing.ErrorMessage = incoming.ErrorMessage ?? string.Empty;
        }
        else
        {
            int insertIdx = OscMessages.Count;
            for (int i = OscMessages.Count - 1; i >= 0; i--)
            {
                if (CompareChatMessagesAsc(OscMessages[i], incoming) <= 0)
                {
                    insertIdx = i + 1;
                    break;
                }
                insertIdx = i;
            }
            OscMessages.Insert(insertIdx, incoming);
            NotifyChatOscCollectionsState();
            if (scrollToBottom)
            {
                RequestScrollChatToBottom?.Invoke();
            }
        }
        _ = MaybeAutoTranslateDesktopMessageAsync(incoming);
    }

    public async Task EnsureChatTranslatorLoadedAsync()
    {
        EnsureDefaultChatDeviceOption();
        NotifyChatTranslationApiDerivedProperties();
        UpdateChatPollTimerState();
        if (!_config.IsConfigured || !IsCloudAuthenticated) return;
        if (!_chatHasLoadedOnce)
        {
            _chatHasLoadedOnce = true;
            await Task.WhenAll(
                EnsureCloudTranslationApiLoadedAsync(forceRefresh: true),
                RefreshChatMessagesAsync(reset: true));
        }
        else
        {
            await RefreshChatMessagesAsync(reset: false);
        }
    }

    public async Task EnsureCloudTranslationApiLoadedAsync(bool forceRefresh = false)
    {
        if (!_config.IsConfigured || !IsCloudAuthenticated) return;
        if (_hasLoadedCloudTranslationApi && !forceRefresh) return;
        await RefreshCloudTranslationApiConfigAsync();
    }

    public async Task RefreshCloudTranslationApiConfigAsync()
    {
        if (!_config.IsConfigured || !IsCloudAuthenticated) return;
        try
        {
            CloudTranslationApiConfigDto? remote = await _cloud.FetchCloudTranslationApiConfigAsync(_config, SnapshotLifeToken());
            if (remote != null)
            {
                CloudTranslationApi = remote;
                _hasLoadedCloudTranslationApi = true;
            }
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (OperationCanceledException) { /* ignore */ }
        catch { /* non-fatal: keep existing local defaults */ }
    }

    public async Task<(bool Ok, string Message, bool Unauthorized)> SaveCloudTranslationApiConfigAsync(
        CloudTranslationApiConfigDto updated,
        CancellationToken ct = default)
    {
        if (updated == null) return (false, "配置为空", false);
        string type = (updated.TranslationApiType ?? "cloudflare").Trim().ToLowerInvariant();
        if (type is not ("cloudflare" or "google" or "openai")) type = "cloudflare";

        if (type == "openai")
        {
            if (string.IsNullOrWhiteSpace(updated.TranslationApiEndpoint) || string.IsNullOrWhiteSpace(updated.TranslationApiModel))
                return (false, "请填写端点和模型", false);
            if (!Batch1ImageProcessor.IsValidPublicHttpsUrl(updated.TranslationApiEndpoint))
                return (false, "API 端点必须是公网 https:// 地址（禁止 http://、本地或私网地址）。", false);
        }
        if (type == "cloudflare")
        {
            if (string.IsNullOrWhiteSpace(updated.TranslationCloudflareModel))
                updated.TranslationCloudflareModel = Batch1ImageProcessor.DefaultCloudflareAiModel;
            // 1:1 Web TranslationApiDialog.vue:396-403 auto-enables translationApi when saving built-in Workers AI
            updated.TranslationApiEnabled = true;
        }

        // Preserve unrelated providers' keys in local memory while updating ONLY the selected provider's fields.
        CloudTranslationApiConfigDto merged = (CloudTranslationApi ?? new CloudTranslationApiConfigDto()).Clone();
        merged.BioLanguage = string.IsNullOrWhiteSpace(updated.BioLanguage) ? "zh-CN" : updated.BioLanguage.Trim();
        merged.TranslationApiType = type;
        merged.TranslationApiEnabled = updated.TranslationApiEnabled;
        if (type == "cloudflare")
        {
            merged.TranslationCloudflareModel = updated.TranslationCloudflareModel;
            merged.TranslationCloudflarePrompt = updated.TranslationCloudflarePrompt ?? string.Empty;
        }
        else if (type == "google")
        {
            merged.TranslationGoogleApiKey = updated.TranslationGoogleApiKey ?? string.Empty;
        }
        else if (type == "openai")
        {
            merged.TranslationApiEndpoint = updated.TranslationApiEndpoint.Trim();
            merged.TranslationApiKey = updated.TranslationApiKey ?? string.Empty;
            merged.TranslationApiModel = updated.TranslationApiModel.Trim();
            merged.TranslationApiPrompt = updated.TranslationApiPrompt ?? string.Empty;
        }

        try
        {
            if (_config.IsConfigured && IsCloudAuthenticated)
            {
                CancellationToken linkedToken = ct.CanBeCanceled ? ct : SnapshotLifeToken();
                await _cloud.SaveCloudTranslationApiConfigAsync(_config, merged, linkedToken);
            }
            CloudTranslationApi = merged;
            _hasLoadedCloudTranslationApi = true;
            OscTranslationProvider = merged.TranslationApiEnabled ? type : "none";
            SaveUiPreferencesQuietly();
            GlobalStatusMessage = "翻译设置已保存";
            return (true, "翻译设置已保存", false);
        }
        catch (CloudUnauthorizedException uex)
        {
            HandleCloudUnauthorized(uex.Message);
            return (false, uex.Message, true);
        }
        catch (OperationCanceledException)
        {
            return (false, "请求已取消", false);
        }
        catch (Exception ex)
        {
            string msg = $"保存翻译设置失败：{FormatFriendlyError(ex)}";
            GlobalErrorMessage = msg;
            return (false, msg, false);
        }
    }

    private void UpdateChatPollTimerState()
    {
        bool shouldRun = Volatile.Read(ref _disposed) == 0 &&
                         !_isWindowBackgroundSuspended &&
                         IsMainWorkspaceReady &&
                         IsCloudAuthenticated &&
                         string.Equals(ActiveNavKey, "gallery_tools", StringComparison.OrdinalIgnoreCase) &&
                         IsToolsOscChatTab;
        if (!shouldRun)
        {
            StopChatPollTimer();
            return;
        }
        if (_chatPollTimer == null)
        {
            _chatPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
            _chatPollTickHandler = async (_, _) =>
            {
                try
                {
                    if (Volatile.Read(ref _disposed) == 0 &&
                        IsMainWorkspaceReady &&
                        IsCloudAuthenticated &&
                        string.Equals(ActiveNavKey, "gallery_tools", StringComparison.OrdinalIgnoreCase) &&
                        IsToolsOscChatTab &&
                        !IsChatLoadingMessages)
                    {
                        await RefreshChatMessagesAsync(reset: false, silentError: true);
                    }
                }
                catch (OperationCanceledException) { /* ignore */ }
                catch { /* silent background poll */ }
            };
            _chatPollTimer.Tick += _chatPollTickHandler;
        }
        if (!_chatPollTimer.IsEnabled)
        {
            _chatPollTimer.Start();
        }
    }

    private void StopChatPollTimer()
    {
        if (_chatPollTimer == null) return;
        try
        {
            _chatPollTimer.Stop();
            if (_chatPollTickHandler != null)
            {
                _chatPollTimer.Tick -= _chatPollTickHandler;
            }
        }
        catch { /* ignore */ }
        _chatPollTimer = null;
        _chatPollTickHandler = null;
    }

    [RelayCommand]
    public async Task ReloadChatMessagesAsync() => await RefreshChatMessagesAsync(reset: true);

    public async Task RefreshChatMessagesAsync(bool reset = false, bool silentError = false)
    {
        EnsureDefaultChatDeviceOption();
        if (!_config.IsConfigured || !IsCloudAuthenticated) return;
        if (IsChatLoadingMessages) return;

        int startSaveGen = _chatConfigSaveGeneration;
        long sessionEpoch = CurrentSwrSessionEpoch;
        string swrScope = CurrentSwrScopeKey;
        // Capture emptiness BEFORE SWR hydration so remote deletions/clears are never missed as ghost rows
        bool wasEmptyBeforeHydrate = OscMessages.Count == 0;
        string? hydratedChatHash = null;
        if (wasEmptyBeforeHydrate && !string.IsNullOrEmpty(swrScope) &&
            _swrCache.TryRead<SwrChatMessagesSnapshot>(swrScope, "chat_messages_recent", out var cachedChat, out string cHash) &&
            cachedChat != null && cachedChat.Messages.Count > 0)
        {
            hydratedChatHash = cHash;
            foreach (var m in cachedChat.Messages) OscMessages.Add(m);
            HasMoreChatMessages = cachedChat.HasMore;
            _chatNextBefore = cachedChat.NextBefore;
            _chatNextBeforeId = cachedChat.NextBeforeId;
            NotifyChatOscCollectionsState();
            RequestScrollChatToBottom?.Invoke();
        }
        IsChatLoadingMessages = hydratedChatHash == null;
        try
        {
            ChatMessagesPageResult page = await _cloud.FetchChatMessagesPageAsync(
                _config, limit: ChatMessagesPageSize, heartbeat: true, ct: SnapshotLifeToken());
            if (CurrentSwrSessionEpoch != sessionEpoch || !IsCloudAuthenticated || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            List<OscChatMessageItem> ordered = page.Messages.OrderBy(m => m.CreatedAt, StringComparer.Ordinal)
                .ThenBy(m => m.Id, StringComparer.Ordinal).ToList();

            bool chatChanged = true;
            if (!string.IsNullOrEmpty(swrScope) && IsSwrContextValid(swrScope, sessionEpoch))
            {
                var snap = new SwrChatMessagesSnapshot
                {
                    HasMore = page.HasMore,
                    NextBefore = page.NextBefore,
                    NextBeforeId = page.NextBeforeId,
                    Messages = ordered
                };
                bool diskChanged = _swrCache.WriteIfChanged(swrScope, "chat_messages_recent", snap, out string newHash);
                MarkSwrCacheStatsDirty();
                if (!diskChanged && hydratedChatHash != null &&
                    string.Equals(hydratedChatHash, newHash, StringComparison.Ordinal) &&
                    OscMessages.Count == ordered.Count)
                {
                    chatChanged = false;
                }
            }

            bool shouldFullReplace = reset || wasEmptyBeforeHydrate || hydratedChatHash != null;
            if (shouldFullReplace && chatChanged)
            {
                OscMessages.Clear();
                foreach (var m in ordered) OscMessages.Add(m);
                HasMoreChatMessages = page.HasMore;
                _chatNextBefore = page.NextBefore;
                _chatNextBeforeId = page.NextBeforeId;
                NotifyChatOscCollectionsState();
                RequestScrollChatToBottom?.Invoke();
                foreach (var item in ordered)
                {
                    _ = MaybeAutoTranslateDesktopMessageAsync(item);
                }
            }
            else if (!shouldFullReplace)
            {
                // Reconcile the latest page window so remote deletes/clears are pruned even during background polls
                if (ordered.Count == 0 && !page.HasMore)
                {
                    if (OscMessages.Count > 0)
                    {
                        OscMessages.Clear();
                        HasMoreChatMessages = false;
                        _chatNextBefore = string.Empty;
                        _chatNextBeforeId = string.Empty;
                        NotifyChatOscCollectionsState();
                    }
                }
                else
                {
                    var latestIds = new HashSet<string>(ordered.Select(x => x.Id), StringComparer.Ordinal);
                    string windowFloorTs = ordered.Count > 0 ? ordered[0].CreatedAt : string.Empty;
                    bool pruned = false;
                    for (int i = OscMessages.Count - 1; i >= 0; i--)
                    {
                        OscChatMessageItem existing = OscMessages[i];
                        bool inLatestWindow = string.IsNullOrEmpty(windowFloorTs) ||
                                              string.CompareOrdinal(existing.CreatedAt, windowFloorTs) >= 0;
                        if (inLatestWindow && !latestIds.Contains(existing.Id))
                        {
                            OscMessages.RemoveAt(i);
                            pruned = true;
                        }
                    }
                    foreach (var m in ordered) UpsertChatMessage(m, scrollToBottom: false);
                    if (pruned) NotifyChatOscCollectionsState();
                    if (!HasMoreChatMessages && page.HasMore && OscMessages.Count <= ChatMessagesPageSize)
                    {
                        HasMoreChatMessages = true;
                        _chatNextBefore = page.NextBefore;
                        _chatNextBeforeId = page.NextBeforeId;
                    }
                }
            }

            if (page.Devices != null)
            {
                ReplaceChatDevices(page.Devices);
            }
            if (page.Config != null &&
                startSaveGen == _chatConfigSaveGeneration &&
                !_chatConfigSaveInFlight &&
                !_chatConfigSavePending &&
                DateTimeOffset.UtcNow >= _suppressRemoteChatConfigUntilUtc)
            {
                ApplyCloudChatConfig(page.Config);
            }
            IsChatDbDedicated = page.ChatDbDedicated;
            if (page.WorkersAiQuota != null)
            {
                MergeWorkersAiQuota(page.WorkersAiQuota);
            }
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex)
        {
            if (!silentError)
            {
                GlobalErrorMessage = $"拉取聊天记录失败：{FormatFriendlyError(ex)}";
            }
        }
        finally
        {
            IsChatLoadingMessages = false;
            NotifyChatOscCollectionsState();
        }
    }

    [RelayCommand]
    public async Task LoadMoreChatMessagesAsync()
    {
        if (!_config.IsConfigured || !IsCloudAuthenticated || !HasMoreChatMessages || IsChatLoadingMore || IsChatLoadingMessages)
            return;
        OscChatMessageItem? oldest = OscMessages.FirstOrDefault();
        string cursorBefore = !string.IsNullOrWhiteSpace(_chatNextBefore) ? _chatNextBefore : (oldest?.CreatedAt ?? string.Empty);
        string cursorBeforeId = !string.IsNullOrWhiteSpace(_chatNextBeforeId) ? _chatNextBeforeId : (oldest?.Id ?? string.Empty);
        if (string.IsNullOrWhiteSpace(cursorBefore))
        {
            HasMoreChatMessages = false;
            return;
        }
        IsChatLoadingMore = true;
        try
        {
            ChatMessagesPageResult page = await _cloud.FetchChatMessagesPageAsync(
                _config, limit: ChatMessagesPageSize, before: cursorBefore, beforeId: cursorBeforeId, heartbeat: false, ct: SnapshotLifeToken());
            var existingIds = new HashSet<string>(OscMessages.Select(m => m.Id), StringComparer.Ordinal);
            var prepended = page.Messages
                .Where(m => !string.IsNullOrWhiteSpace(m.Id) && !existingIds.Contains(m.Id))
                .OrderBy(m => m.CreatedAt, StringComparer.Ordinal)
                .ThenBy(m => m.Id, StringComparer.Ordinal)
                .ToList();
            for (int i = 0; i < prepended.Count; i++)
            {
                OscMessages.Insert(i, prepended[i]);
            }
            NotifyChatOscCollectionsState();
            HasMoreChatMessages = page.HasMore && page.Messages.Count > 0;
            _chatNextBefore = page.NextBefore;
            _chatNextBeforeId = page.NextBeforeId;
            foreach (var item in prepended)
            {
                _ = MaybeAutoTranslateDesktopMessageAsync(item);
            }
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { GlobalErrorMessage = $"拉取更早聊天记录失败：{FormatFriendlyError(ex)}"; }
        finally { IsChatLoadingMore = false; }
    }

    [RelayCommand]
    public void SwapOscLanguages()
    {
        if (string.Equals(OscSourceLang, "auto", StringComparison.OrdinalIgnoreCase)) return;
        string prevSrc = OscSourceLang;
        _isApplyingCloudChatConfig = true;
        try
        {
            OscSourceLang = OscTargetLang;
            OscTargetLang = prevSrc;
        }
        finally
        {
            _isApplyingCloudChatConfig = false;
        }
        PersistChatCloudConfigIfUserEdit();
    }

    [RelayCommand]
    public void ApplyChatQuickPhrase(string? phrase)
    {
        if (string.IsNullOrWhiteSpace(phrase)) return;
        OscInputText = phrase;
        ClearOscPreview();
    }

    [RelayCommand]
    public void ClearOscPreview()
    {
        IsOscPreviewVisible = false;
        OscPreviewText = string.Empty;
        OscPreviewTranslatedOnly = string.Empty;
    }

    [RelayCommand]
    public void OpenTranslationApiSettings() => RequestOpenTranslationApiDialog?.Invoke();

    [RelayCommand]
    public void OpenCloudOscSettings() => RequestOpenCloudOscSettingsDialog?.Invoke();

    [RelayCommand]
    public async Task OpenCloudCompanionSettingsAsync() => await SelectNavAsync("settings");

    public async Task<CloudTranslationResult> RunChatTranslationAsync(string rawText, string targetLang, CancellationToken ct = default)
    {
        string trimmed = (rawText ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
            return new CloudTranslationResult { Ok = false, ErrorMessage = "内容为空" };

        string type = (CloudTranslationApi?.TranslationApiType ?? "cloudflare").Trim().ToLowerInvariant();
        string? promptOverride = type == "cloudflare"
            ? Batch1ImageProcessor.BuildChatTranslationPrompt(OscSourceLang, targetLang, CloudTranslationApi?.TranslationCloudflarePrompt)
            : (type == "openai"
                ? Batch1ImageProcessor.BuildChatTranslationPrompt(OscSourceLang, targetLang, CloudTranslationApi?.TranslationApiPrompt)
                : null);

        CloudTranslationResult res = await _cloud.TranslateTextUnifiedAsync(
            _config,
            CloudTranslationApi ?? new CloudTranslationApiConfigDto(),
            trimmed,
            targetLang,
            OscSourceLang,
            promptOverride: promptOverride,
            allowWhenDisabled: false,
            isTestEndpoint: false,
            ct: ct);

        if (res.Quota != null)
        {
            MergeWorkersAiQuota(res.Quota);
        }
        return res;
    }

    public async Task<CloudTranslationResult> TestCloudTranslationApiAsync(CloudTranslationApiConfigDto draft, CancellationToken ct = default)
    {
        if (draft == null)
            return new CloudTranslationResult { Ok = false, ErrorMessage = "配置为空" };
        if (!_config.IsConfigured || !IsCloudAuthenticated)
            return new CloudTranslationResult { Ok = false, ErrorMessage = "请先连接并认证云端服务" };

        try
        {
            CloudTranslationResult res = await _cloud.TranslateTextUnifiedAsync(
                _config,
                draft,
                "Hello world",
                "zh-CN",
                "auto",
                promptOverride: null,
                allowWhenDisabled: true,
                isTestEndpoint: true,
                ct: ct);

            if (res.Quota != null)
            {
                MergeWorkersAiQuota(res.Quota);
            }
            return res;
        }
        catch (CloudUnauthorizedException uex)
        {
            HandleCloudUnauthorized(uex.Message);
            return new CloudTranslationResult { Ok = false, Unauthorized = true, ErrorMessage = uex.Message };
        }
    }

    public async Task<(bool Ok, List<string> Models, string ErrorMessage, bool Unauthorized)> FetchOpenAiTranslationModelsForDialogAsync(
        string endpoint,
        string apiKey,
        CancellationToken ct = default)
    {
        if (!_config.IsConfigured || !IsCloudAuthenticated)
            return (false, new List<string>(), "请先连接并认证云端服务", false);
        try
        {
            var (ok, models, err) = await _cloud.FetchOpenAiTranslationModelsAsync(_config, endpoint, apiKey, ct);
            return (ok, models, err, false);
        }
        catch (CloudUnauthorizedException uex)
        {
            HandleCloudUnauthorized(uex.Message);
            return (false, new List<string>(), uex.Message, true);
        }
    }

    [RelayCommand]
    public async Task PreviewOscTranslationAsync()
    {
        string raw = (OscInputText ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw) || IsChatTranslatingDraft || IsChatSending) return;
        if (!IsTranslationApiConfigured)
        {
            GlobalErrorMessage = "尚未开启或配置翻译 API：可切换为「仅原文（不翻译）」直接发送，或先配置翻译引擎。";
            RequestOpenTranslationApiDialog?.Invoke();
            return;
        }
        IsChatTranslatingDraft = true;
        try
        {
            CloudTranslationResult res = await RunChatTranslationAsync(raw, OscTargetLang, SnapshotLifeToken());
            if (!res.Ok || string.IsNullOrWhiteSpace(res.TranslatedText))
            {
                GlobalErrorMessage = string.IsNullOrWhiteSpace(res.ErrorMessage) ? "翻译失败" : res.ErrorMessage;
                return;
            }
            OscPreviewTranslatedOnly = res.TranslatedText;
            var composed = Batch1ImageProcessor.ComposeOscChatboxPayload(raw, res.TranslatedText, OscDisplayFormat);
            OscPreviewText = composed.Text;
            IsOscPreviewVisible = true;
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { GlobalErrorMessage = $"翻译失败：{FormatFriendlyError(ex)}"; }
        finally { IsChatTranslatingDraft = false; }
    }

    [RelayCommand]
    public async Task SendPreviewToVrchatAsync()
    {
        string preview = (OscPreviewText ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(preview)) return;
        string sourceText = !string.IsNullOrWhiteSpace(OscInputText) ? OscInputText.Trim() : preview;
        string translatedOnly = !string.IsNullOrWhiteSpace(OscPreviewTranslatedOnly) ? OscPreviewTranslatedOnly : preview;
        await DispatchChatMessageAsync(sourceText, translatedOnly, preview, OscDisplayFormat);
    }

    [RelayCommand]
    public async Task SendOscChatAsync()
    {
        string raw = (OscInputText ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw) || IsChatSending || IsChatTranslatingDraft) return;

        if (IsOscPreviewVisible && !string.IsNullOrWhiteSpace(OscPreviewText))
        {
            await SendPreviewToVrchatAsync();
            return;
        }

        if (!ShouldTranslateOnSend)
        {
            await DispatchChatMessageAsync(raw, string.Empty, raw, "source_only");
            return;
        }

        IsChatTranslatingDraft = true;
        CloudTranslationResult transRes;
        try
        {
            transRes = await RunChatTranslationAsync(raw, OscTargetLang, SnapshotLifeToken());
        }
        catch (CloudUnauthorizedException uex)
        {
            HandleCloudUnauthorized(uex.Message);
            return;
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            GlobalErrorMessage = $"翻译失败：{FormatFriendlyError(ex)}";
            return;
        }
        finally
        {
            IsChatTranslatingDraft = false;
        }

        if (!transRes.Ok || string.IsNullOrWhiteSpace(transRes.TranslatedText))
        {
            GlobalErrorMessage = string.IsNullOrWhiteSpace(transRes.ErrorMessage) ? "翻译失败" : transRes.ErrorMessage;
            return;
        }

        var composed = Batch1ImageProcessor.ComposeOscChatboxPayload(raw, transRes.TranslatedText, OscDisplayFormat);
        await DispatchChatMessageAsync(raw, transRes.TranslatedText, composed.Text, OscDisplayFormat);
    }

    private async Task DispatchChatMessageAsync(string sourceText, string translatedText, string sentText, string displayMode)
    {
        var sanitized = Batch1ImageProcessor.SanitizeOscChatboxText(sentText);
        if (string.IsNullOrEmpty(sanitized.Text)) return;

        IsChatSending = true;
        try
        {
            NotifyChatTypingStopped();
            int sendPort = Batch1ImageProcessor.NormalizeOscPort(OscSendPort, Batch1ImageProcessor.DefaultOscSendPort);
            OscSendRouteDecision route = ResolveEffectiveOscSendRoute();

            if (_config.IsConfigured && IsCloudAuthenticated)
            {
                // Desktop smart OSC split routing:
                // 1) Local PC target (`__local__`, local deviceId, or auto with local VRChat/local device):
                //    transmit directly over loopback 127.0.0.1:{sendPort} UDP, then persist history to Cloud with
                //    `sendToVrc: false` so Cloud NEVER double-dispatches or double-chimes!
                // 2) Remote PC target: NEVER emit local UDP; always relay through Cloud Worker (`sendToVrc: true`).
                if (OscEnabled && route.UseLocalDirectIp)
                {
                    bool localSent = await SendLocalOscChatboxUdpAsync(sanitized.Text, OscImmediate, OscPlaySfx, sendPort);
                    string localErr = localSent ? string.Empty : $"本机 UDP 127.0.0.1:{sendPort} 发送失败";

                    CloudChatSendResult sendRes = await _cloud.SendCloudChatMessageAsync(
                        _config,
                        sourceText,
                        translatedText,
                        sanitized.Text,
                        OscSourceLang,
                        OscTargetLang,
                        displayMode,
                        OscImmediate,
                        OscPlaySfx,
                        sendPort,
                        route.CloudTargetDeviceId,
                        sendToVrc: false,
                        localDeliveryStatus: localSent ? "sent" : "failed",
                        localErrorMessage: localErr,
                        ct: SnapshotLifeToken());

                    if (sendRes.Message != null)
                    {
                        sendRes.Message.Status = localSent ? "sent" : "failed";
                        sendRes.Message.ErrorMessage = localErr;
                        UpsertChatMessage(sendRes.Message, scrollToBottom: true);
                    }
                    if (localSent)
                    {
                        GlobalStatusMessage = $"已通过本机 127.0.0.1:{sendPort} 直发 VRChat 并同步云端记录";
                    }
                    else
                    {
                        GlobalErrorMessage = $"已记录到云端，但本机 127.0.0.1:{sendPort} 发送失败，请检查 VRChat OSC 开关与端口";
                    }
                }
                else
                {
                    CloudChatSendResult sendRes = await _cloud.SendCloudChatMessageAsync(
                        _config,
                        sourceText,
                        translatedText,
                        sanitized.Text,
                        OscSourceLang,
                        OscTargetLang,
                        displayMode,
                        OscImmediate,
                        OscPlaySfx,
                        sendPort,
                        route.CloudTargetDeviceId,
                        sendToVrc: OscEnabled,
                        ct: SnapshotLifeToken());

                    string delivery = (sendRes.DeliveryStatus ?? string.Empty).Trim().ToLowerInvariant();
                    if (sendRes.Message != null)
                    {
                        UpsertChatMessage(sendRes.Message, scrollToBottom: true);
                    }
                    if (!OscEnabled)
                    {
                        GlobalStatusMessage = "已记录至云端聊天库（OSC 发送当前已暂停）";
                    }
                    else if (delivery == "dispatched")
                    {
                        GlobalStatusMessage = $"已通过云端实时下发至 {route.RouteDisplayLabel}";
                    }
                    else if (delivery == "queued")
                    {
                        GlobalStatusMessage = $"已入队云端，等待目标电脑（{route.RouteDisplayLabel}）经 OSC 发送";
                    }
                    else if (delivery == "failed")
                    {
                        GlobalErrorMessage = string.IsNullOrWhiteSpace(sendRes.ErrorMessage)
                            ? $"云端 OSC 下发失败（{route.RouteDisplayLabel}），请检查目标电脑同步插件或 VRCXD 伴侣状态"
                            : sendRes.ErrorMessage;
                    }
                    else
                    {
                        GlobalStatusMessage = "已记录至云端聊天库";
                    }
                }
            }
            else
            {
                bool localOk = OscEnabled && await SendLocalOscChatboxUdpAsync(sanitized.Text, OscImmediate, OscPlaySfx, sendPort);
                UpsertChatMessage(new OscChatMessageItem
                {
                    Id = "local_" + Guid.NewGuid().ToString("N")[..10],
                    Direction = "web_to_vrc",
                    SourceText = sourceText,
                    TranslatedText = translatedText,
                    SentText = sanitized.Text,
                    SourceLang = OscSourceLang,
                    TargetLang = string.Equals(displayMode, "source_only", StringComparison.OrdinalIgnoreCase) ? string.Empty : OscTargetLang,
                    DisplayMode = Batch1ImageProcessor.NormalizeChatDisplayMode(displayMode),
                    OscPort = sendPort,
                    Immediate = OscImmediate,
                    PlaySfx = OscPlaySfx,
                    Status = localOk ? "sent" : "synced",
                    CreatedAt = DateTimeOffset.UtcNow.ToString("O")
                }, scrollToBottom: true);
                GlobalStatusMessage = localOk ? $"已通过本机 127.0.0.1:{sendPort} 发送至 VRChat 聊天框" : "已记录到本地对话流";
            }

            OscInputText = string.Empty;
            ClearOscPreview();
            InvalidateSwrCacheKey("chat_messages_recent");
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex)
        {
            GlobalErrorMessage = $"发送聊天对话失败：{FormatFriendlyError(ex)}";
        }
        finally
        {
            IsChatSending = false;
        }
    }

    private Task<bool> SendLocalOscChatboxUdpAsync(string text, bool immediate, bool playSfx, int port)
    {
        if (LocalOscChatboxSenderOverride != null)
        {
            return LocalOscChatboxSenderOverride(text, immediate, playSfx, port);
        }
        return TrySendLocalOscUdpAsync(text, immediate, playSfx, port);
    }

    private Task<bool> SendLocalOscTypingUdpAsync(bool typing, int port)
    {
        if (LocalOscTypingSenderOverride != null)
        {
            return LocalOscTypingSenderOverride(typing, port);
        }
        return TrySendLocalOscTypingUdpAsync(typing, port);
    }

    private static async Task<bool> TrySendLocalOscTypingUdpAsync(bool typing, int port)
    {
        try
        {
            byte[] pkt = OscProtocol.BuildChatboxTypingPacket(typing);
            using var udp = new UdpClient();
            await udp.SendAsync(pkt, pkt.Length, "127.0.0.1", Math.Clamp(port, 1024, 65535));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> TrySendLocalOscUdpAsync(string text, bool immediate, bool playSfx, int port)
    {
        try
        {
            byte[] packet = OscProtocol.BuildChatboxInputPacket(text, immediate: immediate, playSfx: playSfx);
            using var udp = new UdpClient();
            await udp.SendAsync(packet, packet.Length, "127.0.0.1", Math.Clamp(port, 1024, 65535));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task MaybeAutoTranslateDesktopMessageAsync(OscChatMessageItem msg)
    {
        if (!OscAutoTranslate || !OscAutoTranslateDesktop || !IsTranslationApiConfigured) return;
        if (msg == null || string.IsNullOrWhiteSpace(msg.Id) || string.IsNullOrWhiteSpace(msg.SourceText)) return;
        if (!string.IsNullOrWhiteSpace(msg.TranslatedText)) return;
        if (!string.Equals(msg.Direction, "desktop_sync", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(msg.Direction, "peer_incoming", StringComparison.OrdinalIgnoreCase))
            return;
        if (!_autoTranslatedChatIds.Add(msg.Id) || msg.IsTranslating) return;
        await TranslateExistingChatMessageAsync(msg, silent: true);
    }

    [RelayCommand]
    public async Task TranslateChatMessageAsync(OscChatMessageItem? msg) =>
        await TranslateExistingChatMessageAsync(msg, silent: false);

    private async Task TranslateExistingChatMessageAsync(OscChatMessageItem? msg, bool silent)
    {
        if (msg == null || string.IsNullOrWhiteSpace(msg.SourceText) || msg.IsTranslating) return;
        if (!IsTranslationApiConfigured)
        {
            if (!silent)
            {
                GlobalErrorMessage = "尚未开启或配置翻译 API，请先配置翻译引擎。";
                RequestOpenTranslationApiDialog?.Invoke();
            }
            return;
        }
        msg.IsTranslating = true;
        try
        {
            CloudTranslationResult res = await RunChatTranslationAsync(msg.SourceText, OscTargetLang, SnapshotLifeToken());
            if (!res.Ok || string.IsNullOrWhiteSpace(res.TranslatedText))
            {
                if (!silent)
                    GlobalErrorMessage = string.IsNullOrWhiteSpace(res.ErrorMessage) ? "翻译失败" : res.ErrorMessage;
                return;
            }
            if (_config.IsConfigured && IsCloudAuthenticated && !msg.Id.StartsWith("local_", StringComparison.Ordinal))
            {
                OscChatMessageItem? updated = await _cloud.PatchCloudChatMessageTranslationAsync(
                    _config, msg.Id, res.TranslatedText, OscTargetLang, SnapshotLifeToken());
                if (updated != null)
                {
                    UpsertChatMessage(updated, scrollToBottom: false);
                    InvalidateSwrCacheKey("chat_messages_recent");
                    return;
                }
            }
            msg.TranslatedText = res.TranslatedText;
            msg.TargetLang = OscTargetLang;
            InvalidateSwrCacheKey("chat_messages_recent");
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex)
        {
            if (!silent) GlobalErrorMessage = $"翻译失败：{FormatFriendlyError(ex)}";
        }
        finally
        {
            msg.IsTranslating = false;
        }
    }

    [RelayCommand]
    public async Task ResendOscMessageAsync(OscChatMessageItem? msg)
    {
        if (msg == null || IsChatSending) return;
        string toSend = msg.PrimaryText;
        if (string.IsNullOrWhiteSpace(toSend)) return;
        await DispatchChatMessageAsync(
            string.IsNullOrWhiteSpace(msg.SourceText) ? toSend : msg.SourceText,
            msg.TranslatedText ?? string.Empty,
            toSend,
            string.IsNullOrWhiteSpace(msg.DisplayMode) ? "source_only" : msg.DisplayMode);
    }

    [RelayCommand]
    public async Task DeleteOscMessageAsync(OscChatMessageItem? msg)
    {
        if (msg == null || string.IsNullOrWhiteSpace(msg.Id)) return;
        if (_config.IsConfigured && IsCloudAuthenticated && !msg.Id.StartsWith("local_", StringComparison.Ordinal))
        {
            try
            {
                var (ok, err) = await _cloud.DeleteCloudChatMessageAsync(_config, msg.Id, SnapshotLifeToken());
                if (!ok)
                {
                    GlobalErrorMessage = $"删除记录失败：{err}";
                    return;
                }
            }
            catch (CloudUnauthorizedException uex)
            {
                HandleCloudUnauthorized(uex.Message);
                return;
            }
            catch (OperationCanceledException) { return; }
        }
        OscMessages.Remove(msg);
        NotifyChatOscCollectionsState();
        InvalidateSwrCacheKey("chat_messages_recent");
    }

    [RelayCommand]
    public async Task ClearOscHistoryAsync()
    {
        if (OscMessages.Count == 0 || IsChatClearingHistory) return;
        if (DialogHost != null)
        {
            AlertDialogResult res = await DialogHost.ShowAlertAsync(
                "清空聊天记录",
                "确定要清空云端保存的所有聊天翻译记录吗？",
                confirmText: "确定清空",
                isDanger: true);
            if (!res.Confirmed) return;
        }

        IsChatClearingHistory = true;
        try
        {
            if (_config.IsConfigured && IsCloudAuthenticated)
            {
                var (ok, err) = await _cloud.DeleteCloudChatMessageAsync(_config, msgId: null, ct: SnapshotLifeToken());
                if (!ok)
                {
                    GlobalErrorMessage = $"删除记录失败：{err}";
                    return;
                }
            }
            OscMessages.Clear();
            HasMoreChatMessages = false;
            _chatNextBefore = string.Empty;
            _chatNextBeforeId = string.Empty;
            _autoTranslatedChatIds.Clear();
            ClearOscPreview();
            NotifyChatOscCollectionsState();
            InvalidateSwrCacheKey("chat_messages_recent");
            GlobalStatusMessage = "已清空聊天记录";
        }
        catch (CloudUnauthorizedException uex) { HandleCloudUnauthorized(uex.Message); }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex) { GlobalErrorMessage = $"删除记录失败：{FormatFriendlyError(ex)}"; }
        finally { IsChatClearingHistory = false; }
    }

    // --- Typing Indicator Sync (1:1 Web ChatTranslator.vue:1797-1840) ---
    private void HandleChatDraftTypingIndicator(string? text)
    {
        if (!OscSyncTyping || !OscEnabled) return;
        bool hasText = !string.IsNullOrWhiteSpace(text);
        if (!hasText)
        {
            NotifyChatTypingStopped();
            return;
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (!_isChatTypingActive || (now - _lastChatTypingSentUtc).TotalSeconds > 4.0)
        {
            _isChatTypingActive = true;
            _lastChatTypingSentUtc = now;
            _ = SendTypingIndicatorBestEffortAsync(true);
        }
        CancellationTokenSource nextCts = new();
        CancellationTokenSource? prev = Interlocked.Exchange(ref _chatTypingResetCts, nextCts);
        if (prev != null)
        {
            try { prev.Cancel(); } catch { /* ignore */ }
            try { prev.Dispose(); } catch { /* ignore */ }
        }
        CancellationToken token = nextCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(4500, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!token.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                        {
                            NotifyChatTypingStopped();
                        }
                    });
                }
            }
            catch { /* ignore */ }
        });
    }

    private void NotifyChatTypingStopped()
    {
        CancellationTokenSource? prev = Interlocked.Exchange(ref _chatTypingResetCts, null);
        if (prev != null)
        {
            try { prev.Cancel(); } catch { /* ignore */ }
            try { prev.Dispose(); } catch { /* ignore */ }
        }
        if (_isChatTypingActive)
        {
            _isChatTypingActive = false;
            _ = SendTypingIndicatorBestEffortAsync(false);
        }
    }

    internal async Task SendTypingIndicatorBestEffortAsync(bool typing)
    {
        try
        {
            if (!OscEnabled) return;
            int port = Batch1ImageProcessor.NormalizeOscPort(OscSendPort, Batch1ImageProcessor.DefaultOscSendPort);
            OscSendRouteDecision route = ResolveEffectiveOscSendRoute();
            if (route.UseLocalDirectIp)
            {
                await SendLocalOscTypingUdpAsync(typing, port);
            }
            else if (_config.IsConfigured && IsCloudAuthenticated)
            {
                await _cloud.SendCloudChatTypingAsync(_config, typing, port, route.CloudTargetDeviceId, SnapshotLifeToken());
            }
        }
        catch { /* non-fatal typing indicator */ }
    }

    private void ResetChatTranslatorSession()
    {
        StopChatPollTimer();
        NotifyChatTypingStopped();
        _chatHasLoadedOnce = false;
        _hasLoadedCloudTranslationApi = false;
        _chatConfigSavePending = false;
        _chatConfigSaveGeneration++;
        _suppressRemoteChatConfigUntilUtc = DateTimeOffset.MinValue;
        _autoTranslatedChatIds.Clear();
        OscMessages.Clear();
        ChatAgentDevices.Clear();
        EnsureDefaultChatDeviceOption();
        HasMoreChatMessages = false;
        _chatNextBefore = string.Empty;
        _chatNextBeforeId = string.Empty;
        OscInputText = string.Empty;
        ClearOscPreview();
        ApplyCloudChatConfig(new ChatTranslatorCloudConfigDto());
        WorkersAiQuota = new WorkersAiDailyQuotaDto();
        CloudTranslationApi = new CloudTranslationApiConfigDto();
        NotifyChatOscCollectionsState();
        NotifyChatDeviceDerivedProperties();
        NotifyChatTranslationApiDerivedProperties();
    }
}
