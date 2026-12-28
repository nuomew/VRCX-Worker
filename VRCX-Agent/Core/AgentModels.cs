using System;
using System.Collections.Generic;
using System.Reflection;
using Newtonsoft.Json;

namespace VRCX.Agent.Core;

/// <summary>
/// Single source of truth for the VRCX.Agent release version.
/// Reads the MSBuild-injected AssemblyInformationalVersion when running as VRCX.Agent
/// so CI releases cannot drift from `.csproj`, falling back to <see cref="FallbackVersion"/>.
/// </summary>
public static class AgentMetadata
{
    public const string FallbackVersion = "1.14.13";

    public static string Version { get; } = ResolveAssemblyVersion();

    private static string ResolveAssemblyVersion()
    {
        try
        {
            Assembly asm = typeof(AgentMetadata).Assembly;
            string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return ResolveVersionFromAssembly(asm.GetName().Name, info);
        }
        catch
        {
            // Fall back to embedded literal
        }
        return FallbackVersion;
    }

    internal static string ResolveVersionFromAssembly(string? assemblyName, string? informationalVersion)
    {
        if (string.Equals(assemblyName, "VRCXD", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(assemblyName, "VRCX.Agent", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(assemblyName, "VRCD", StringComparison.OrdinalIgnoreCase))
        {
            return NormalizeInformationalVersion(informationalVersion, FallbackVersion);
        }
        return FallbackVersion;
    }

    internal static string NormalizeInformationalVersion(string? informationalVersion, string fallback = FallbackVersion)
    {
        if (string.IsNullOrWhiteSpace(informationalVersion))
        {
            return fallback;
        }
        int plusIdx = informationalVersion.IndexOf('+');
        string clean = (plusIdx > 0 ? informationalVersion.Substring(0, plusIdx) : informationalVersion).Trim();
        return string.IsNullOrEmpty(clean) ? fallback : clean;
    }
}

/// <summary>
/// Persisted configuration and sync secret for a Windows VRCX.Agent instance.
/// Encrypted at rest via Windows DPAPI by AgentConfigStore.
/// </summary>
public sealed class AgentConfig
{
    public const int DefaultSyncIntervalSeconds = 60;
    public const int MinSyncIntervalSeconds = 30;
    public const int MaxSyncIntervalSeconds = 3600;

    public string CloudUrl { get; set; } = string.Empty;
    public string SyncSecret { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    /// <summary>Cached read-only device name returned by the Web Cloud Hub; empty until synced.</summary>
    public string DeviceName { get; set; } = string.Empty;
    public int SyncIntervalSeconds { get; set; } = DefaultSyncIntervalSeconds;
    /// <summary>True when connected backend is standalone VRCXD-Server (unlimited real-time sync); false for Cloudflare Workers.</summary>
    public bool IsStandaloneServer { get; set; } = false;
    /// <summary>False = Overseas (Direct / Proxy Off), True = Mainland China (Proxy On).</summary>
    public bool ProxyEnabled { get; set; } = false;
    /// <summary>Optional proxy URL (http/https/socks5) when ProxyEnabled is true; empty follows Windows system proxy.</summary>
    public string ProxyAddress { get; set; } = string.Empty;
    /// <summary>Whether to upload VRChat screenshots to Cloud Gallery on scheduled sync ticks (default: false / off).</summary>
    public bool AutoUploadScreenshots { get; set; } = false;
    /// <summary>Whether to resize & compress uploaded screenshots to WebP <=1600px (default: false / upload original).</summary>
    public bool CompressScreenshots { get; set; } = false;
    /// <summary>Whether to automatically check GitHub Releases for newer VRCX.Agent versions in background (default: true).</summary>
    public bool AutoCheckUpdates { get; set; } = true;
    public bool WritePngMetadata { get; set; } = true;
    public bool AutoLaunchAppsEnabled { get; set; } = true;
    /// <summary>Whether OSC chatbox sync & remote send commands are enabled (default: true).</summary>
    public bool OscChatSyncEnabled { get; set; } = true;
    /// <summary>Local VRChat OSC listening UDP port (default: 9000, strictly 127.0.0.1).</summary>
    public int OscSendPort { get; set; } = OscProtocol.DefaultVrChatOscSendPort;
    /// <summary>Optional local loopback OSC relay listener (default: false; captures third-party OSC chatbox input).</summary>
    public bool OscListenEnabled { get; set; } = false;
    /// <summary>Local loopback UDP port for optional OSC relay listener (default: 9002).</summary>
    public int OscListenPort { get; set; } = OscProtocol.DefaultOscRelayListenPort;
    /// <summary>When OSC relay listener captures /chatbox/input, also forward it to VRChat's OscSendPort.</summary>
    public bool OscForwardToVrchat { get; set; } = true;
    public string VrChatLogDirectory { get; set; } = string.Empty;
    public string AutoLaunchDirectory { get; set; } = string.Empty;
    public string VrChatExecutableOverride { get; set; } = string.Empty;

    [JsonIgnore]
    public bool IsConfigured => !string.IsNullOrWhiteSpace(CloudUrl);

    public int EffectiveSyncIntervalSeconds =>
        IsStandaloneServer
            ? 0
            : Math.Clamp(SyncIntervalSeconds <= 0 ? DefaultSyncIntervalSeconds : SyncIntervalSeconds, MinSyncIntervalSeconds, MaxSyncIntervalSeconds);

    /// <summary>
    /// Ensures a stable ASCII-safe device identifier for multi-PC identification when using shared AGENT_SYNC_KEY.
    /// When authenticating with a Web-generated per-device Sync Key, the server binds the authoritative deviceId.
    /// </summary>
    public string EnsureDeviceId()
    {
        if (!string.IsNullOrWhiteSpace(DeviceId) && HmacSigner.IsValidSyncSecret(DeviceId))
        {
            return DeviceId.Trim();
        }
        string seed = $"{Environment.MachineName}:{Environment.UserName}";
        DeviceId = "win-" + HmacSigner.Sha256Hex(seed).Substring(0, 12);
        return DeviceId;
    }

    public AgentConfig Clone()
    {
        return new AgentConfig
        {
            CloudUrl = CloudUrl,
            SyncSecret = SyncSecret,
            DeviceId = DeviceId,
            DeviceName = DeviceName,
            SyncIntervalSeconds = SyncIntervalSeconds,
            IsStandaloneServer = IsStandaloneServer,
            ProxyEnabled = ProxyEnabled,
            ProxyAddress = ProxyAddress,
            AutoUploadScreenshots = AutoUploadScreenshots,
            CompressScreenshots = CompressScreenshots,
            AutoCheckUpdates = AutoCheckUpdates,
            WritePngMetadata = WritePngMetadata,
            AutoLaunchAppsEnabled = AutoLaunchAppsEnabled,
            OscChatSyncEnabled = OscChatSyncEnabled,
            OscSendPort = OscSendPort,
            OscListenEnabled = OscListenEnabled,
            OscListenPort = OscListenPort,
            OscForwardToVrchat = OscForwardToVrchat,
            VrChatLogDirectory = VrChatLogDirectory,
            AutoLaunchDirectory = AutoLaunchDirectory,
            VrChatExecutableOverride = VrChatExecutableOverride
        };
    }
}

public sealed class LogCursorState
{
    public string FileName { get; set; } = string.Empty;
    public long ByteOffset { get; set; }
    public string LastEventDt { get; set; } = string.Empty;

    /// <summary>
    /// Per-file byte offsets for all processed VRChat output_log_*.txt files,
    /// enabling one-time backfill of older unread log files without re-reading them.
    /// </summary>
    public Dictionary<string, long> FileOffsets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public LogCursorState Clone() => new()
    {
        FileName = FileName,
        ByteOffset = ByteOffset,
        LastEventDt = LastEventDt,
        FileOffsets = FileOffsets is null
            ? new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, long>(FileOffsets, StringComparer.OrdinalIgnoreCase)
    };
}

/// <summary>
/// Normalized GameLog event matching `GameLogIngestItem` in `cloud/src/routes/eventsData.ts`.
/// </summary>
public sealed class GameLogEventItem
{
    [JsonProperty("type")]
    public string Type { get; set; } = string.Empty;

    [JsonProperty("created_at")]
    public string CreatedAt { get; set; } = string.Empty;

    [JsonProperty("location", NullValueHandling = NullValueHandling.Ignore)]
    public string? Location { get; set; }

    [JsonProperty("worldId", NullValueHandling = NullValueHandling.Ignore)]
    public string? WorldId { get; set; }

    [JsonProperty("worldName", NullValueHandling = NullValueHandling.Ignore)]
    public string? WorldName { get; set; }

    [JsonProperty("groupName", NullValueHandling = NullValueHandling.Ignore)]
    public string? GroupName { get; set; }

    [JsonProperty("displayName", NullValueHandling = NullValueHandling.Ignore)]
    public string? DisplayName { get; set; }

    [JsonProperty("userId", NullValueHandling = NullValueHandling.Ignore)]
    public string? UserId { get; set; }

    [JsonProperty("time", NullValueHandling = NullValueHandling.Ignore)]
    public int? Time { get; set; }

    [JsonProperty("videoUrl", NullValueHandling = NullValueHandling.Ignore)]
    public string? VideoUrl { get; set; }

    [JsonProperty("videoName", NullValueHandling = NullValueHandling.Ignore)]
    public string? VideoName { get; set; }

    [JsonProperty("videoId", NullValueHandling = NullValueHandling.Ignore)]
    public string? VideoId { get; set; }

    [JsonProperty("data", NullValueHandling = NullValueHandling.Ignore)]
    public string? Data { get; set; }

    /// <summary>Local-only path for ScreenshotPipeline; excluded from cloud GameLog payload.</summary>
    [JsonIgnore]
    public string? LocalScreenshotPath { get; set; }

    /// <summary>Point-in-time room snapshot captured at the exact log line when a screenshot was taken.</summary>
    [JsonIgnore]
    public LogTailCollector.LiveRoomSnapshot? CapturedRoomSnapshot { get; set; }
}

public sealed class AgentPlayerSnapshot
{
    [JsonProperty("displayName")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonProperty("userId")]
    public string UserId { get; set; } = string.Empty;

    [JsonProperty("joinedAt", NullValueHandling = NullValueHandling.Ignore)]
    public string? JoinedAt { get; set; }
}

public sealed class LiveAgentState
{
    [JsonProperty("vrcRunning")]
    public bool VrcRunning { get; set; }

    [JsonProperty("vrcStartedAt", NullValueHandling = NullValueHandling.Ignore)]
    public string? VrcStartedAt { get; set; }

    [JsonProperty("steamVrRunning")]
    public bool SteamVrRunning { get; set; }

    [JsonProperty("steamVrStartedAt", NullValueHandling = NullValueHandling.Ignore)]
    public string? SteamVrStartedAt { get; set; }

    [JsonProperty("cacheSizeBytes")]
    public long CacheSizeBytes { get; set; }

    [JsonProperty("currentLocation")]
    public string CurrentLocation { get; set; } = string.Empty;

    [JsonProperty("currentWorldId")]
    public string CurrentWorldId { get; set; } = string.Empty;

    [JsonProperty("currentWorldName")]
    public string CurrentWorldName { get; set; } = string.Empty;

    [JsonProperty("playerCount")]
    public int PlayerCount { get; set; }

    [JsonProperty("currentPlayers", NullValueHandling = NullValueHandling.Ignore)]
    public List<AgentPlayerSnapshot>? CurrentPlayers { get; set; }

    [JsonProperty("agentVersion")]
    public string AgentVersion { get; set; } = AgentMetadata.Version;

    [JsonProperty("machineName")]
    public string MachineName { get; set; } = Environment.MachineName;

    [JsonProperty("offlineQueueCount")]
    public int OfflineQueueCount { get; set; }

    [JsonProperty("oscChatSyncEnabled")]
    public bool OscChatSyncEnabled { get; set; } = true;

    [JsonProperty("oscSendPort")]
    public int OscSendPort { get; set; } = OscProtocol.DefaultVrChatOscSendPort;

    [JsonProperty("oscListenEnabled")]
    public bool OscListenEnabled { get; set; }

    [JsonProperty("oscListenPort")]
    public int OscListenPort { get; set; } = OscProtocol.DefaultOscRelayListenPort;

    [JsonProperty("oscForwardToVrchat")]
    public bool OscForwardToVrchat { get; set; } = true;

    /// <summary>
    /// Selects the earliest valid OS process start timestamp, falling back to the previously observed
    /// timestamp or current detection time when Win32 process StartTime access is restricted.
    /// </summary>
    public static DateTimeOffset SelectEarliestStartTimeUtc(
        IEnumerable<DateTimeOffset> candidateStartsUtc,
        DateTimeOffset? previousStartedAtUtc,
        DateTimeOffset fallbackNowUtc)
    {
        DateTimeOffset? earliest = null;
        foreach (DateTimeOffset ts in candidateStartsUtc)
        {
            DateTimeOffset utc = ts.ToUniversalTime();
            if (earliest == null || utc < earliest.Value)
            {
                earliest = utc;
            }
        }
        return earliest ?? previousStartedAtUtc?.ToUniversalTime() ?? fallbackNowUtc.ToUniversalTime();
    }
}

public sealed class PendingRemoteCommand
{
    [JsonProperty("cmdId")]
    public string CmdId { get; set; } = string.Empty;

    [JsonProperty("action")]
    public string Action { get; set; } = string.Empty;

    [JsonProperty("params")]
    public Dictionary<string, object?> Params { get; set; } = new();

    [JsonProperty("expiresAt")]
    public string ExpiresAt { get; set; } = string.Empty;
}

public sealed class AgentSyncIngestResult
{
    [JsonProperty("inserted")]
    public int Inserted { get; set; }

    [JsonProperty("skipped")]
    public int Skipped { get; set; }
}

public sealed class AgentSyncResponse
{
    [JsonProperty("deviceId")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonProperty("deviceName")]
    public string DeviceName { get; set; } = string.Empty;

    [JsonProperty("service")]
    public string Service { get; set; } = string.Empty;

    [JsonProperty("serverMode")]
    public string ServerMode { get; set; } = string.Empty;

    [JsonProperty("syncIntervalUnlimited")]
    public bool SyncIntervalUnlimited { get; set; }

    [JsonProperty("recommendedMaxEvents")]
    public int RecommendedMaxEvents { get; set; }

    [JsonProperty("recommendedMaxBytes")]
    public int RecommendedMaxBytes { get; set; }

    [JsonProperty("syncedAt")]
    public string SyncedAt { get; set; } = string.Empty;

    [JsonProperty("syncIntervalSeconds")]
    public int SyncIntervalSeconds { get; set; } = AgentConfig.DefaultSyncIntervalSeconds;

    [JsonProperty("nextSyncAt")]
    public string NextSyncAt { get; set; } = string.Empty;

    [JsonProperty("ingest")]
    public AgentSyncIngestResult Ingest { get; set; } = new();

    [JsonProperty("chatSessionActive")]
    public bool ChatSessionActive { get; set; }

    [JsonProperty("pendingCommands")]
    public List<PendingRemoteCommand> PendingCommands { get; set; } = new();

    [JsonIgnore]
    public bool IsStandaloneServer =>
        SyncIntervalUnlimited
        || string.Equals(ServerMode, "standalone", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Service, "vrcxd-server", StringComparison.OrdinalIgnoreCase);
}

public sealed class OscChatMessageUpload
{
    [JsonProperty("id")]
    public string Id { get; set; } = string.Empty;

    [JsonProperty("direction")]
    public string Direction { get; set; } = "desktop_sync";

    [JsonProperty("sourceText")]
    public string SourceText { get; set; } = string.Empty;

    [JsonProperty("sentText")]
    public string SentText { get; set; } = string.Empty;

    [JsonProperty("oscAddress")]
    public string OscAddress { get; set; } = OscProtocol.ChatboxInputAddress;

    [JsonProperty("oscPort")]
    public int OscPort { get; set; } = OscProtocol.DefaultVrChatOscSendPort;

    [JsonProperty("immediate")]
    public bool Immediate { get; set; } = true;

    [JsonProperty("playSfx")]
    public bool PlaySfx { get; set; } = true;

    [JsonProperty("createdAt")]
    public string CreatedAt { get; set; } = string.Empty;
}

public sealed class CloudOscConfigDto
{
    [JsonProperty("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonProperty("sendPort")]
    public int SendPort { get; set; } = OscProtocol.DefaultVrChatOscSendPort;

    [JsonProperty("listenEnabled")]
    public bool ListenEnabled { get; set; }

    [JsonProperty("listenPort")]
    public int ListenPort { get; set; } = OscProtocol.DefaultOscRelayListenPort;

    [JsonProperty("forwardToVrchat")]
    public bool ForwardToVrchat { get; set; } = true;
}

public sealed class AgentChatSyncResponse
{
    [JsonProperty("deviceId")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonProperty("syncedAt")]
    public string SyncedAt { get; set; } = string.Empty;

    [JsonProperty("ingested")]
    public int Ingested { get; set; }

    [JsonProperty("chatSessionActive")]
    public bool ChatSessionActive { get; set; }

    [JsonProperty("activeUntilIso")]
    public string ActiveUntilIso { get; set; } = string.Empty;

    [JsonProperty("oscConfig", NullValueHandling = NullValueHandling.Ignore)]
    public CloudOscConfigDto? OscConfig { get; set; }

    [JsonProperty("pendingCommands")]
    public List<PendingRemoteCommand> PendingCommands { get; set; } = new();
}

public sealed class PendingScreenshotTask
{
    public string LocalPath { get; set; } = string.Empty;
    public string TakenAtIso { get; set; } = string.Empty;
    public string WorldId { get; set; } = string.Empty;
    public string WorldName { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;
    public List<Dictionary<string, string>> Players { get; set; } = new();
}

public sealed class CommandExecutionResult
{
    // Only allow local action names and fixed categories through the log template boundary.
    internal string FailureSummary(string action)
    {
        string safeAction = CommandValidator.AllowedActions.Contains(action) ? action : "unknown";
        string reason = Message switch
        {
            "Process.Start returned null" => "ProcessStartFailed",
            "VR overlay unreachable" => "OverlayUnavailable",
            "VRChat was not running" => "ProcessNotRunning",
            "OSC chat sync is disabled in Cloud Chat Translator settings" => "OscDisabled",
            _ when Message?.StartsWith("Could not locate VRChat.exe", StringComparison.Ordinal) == true => "ExecutableMissing",
            _ when Message?.StartsWith("Invalid vrchat://launch", StringComparison.Ordinal) == true => "InvalidLaunchUrl",
            _ when safeAction == "unknown" => "ActionRejected",
            _ => "CommandExecutionFailed"
        };
        return $"Remote command failed. Action={safeAction} reason={reason}";
    }

    [JsonProperty("cmdId")]
    public string CmdId { get; set; } = string.Empty;

    [JsonProperty("status")]
    public string Status { get; set; } = "failed";

    [JsonProperty("message")]
    public string Message { get; set; } = string.Empty;

    [JsonProperty("data", NullValueHandling = NullValueHandling.Ignore)]
    public object? Data { get; set; }
}

public sealed class ScreenshotMetaPayload
{
    [JsonProperty("takenAt")]
    public string TakenAt { get; set; } = string.Empty;

    [JsonProperty("localFilename")]
    public string LocalFilename { get; set; } = string.Empty;

    [JsonProperty("worldId")]
    public string WorldId { get; set; } = string.Empty;

    [JsonProperty("worldName")]
    public string WorldName { get; set; } = string.Empty;

    [JsonProperty("instanceId")]
    public string InstanceId { get; set; } = string.Empty;

    [JsonProperty("players")]
    public List<Dictionary<string, string>> Players { get; set; } = new();

    [JsonProperty("metadata")]
    public Dictionary<string, object> Metadata { get; set; } = new();
}
