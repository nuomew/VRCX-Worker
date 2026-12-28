using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Newtonsoft.Json;
using NLog;
using VRCX.Agent.Core;
using VRCX.Agent.Platform;
using VRCX.Desktop.Shared;

namespace VRCX.SyncPlugin;

public sealed class DualChannelCycleReport
{
    public int UploadBatches { get; set; }
    public int UploadedEvents { get; set; }
    public int LiveQueueBeforeUpload { get; set; }
    public int PullRequests { get; set; }
    public int RssRequests { get; set; }
    public int RssCachedChunks { get; set; }
    public string RssSyncedAt { get; set; } = string.Empty;
    public int CommandsExecuted { get; set; }
    public int OscCommandsExecuted { get; set; }
    public int ScreenshotsUploaded { get; set; }
    public int SyncIntervalSeconds { get; set; } = AgentConfig.DefaultSyncIntervalSeconds;
    public int WebSyncIntervalSeconds { get; set; } = 300;
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public bool VrcRunning { get; set; }
    public bool SteamVrRunning { get; set; }
    public bool OscRealtimeConnected { get; set; }
    public bool OscListening { get; set; }
    public string OscListenError { get; set; } = string.Empty;
    public bool YieldingToStandaloneAgent { get; set; }
    public bool IsStandaloneServer { get; set; }
    public string? UploadError { get; set; }
    public string? PullError { get; set; }
}

/// <summary>
/// Built-in companion sync + real-time OSC coordinator for `VRCX.SyncPlugin`:
/// - Channel A merges state into the final bounded GameLog batch when it fits.
///   and reports full companion telemetry (`vrcRunning`, `steamVrRunning`, `cacheSizeBytes`, `osc*`, `machineName`).
/// - Channel B (Pull + RSS): drains remote commands (`launch_vrc`, `quit_vrc`, `clear_cache`, `send_vr_notify`,
///   `send_osc_chatbox`, `send_osc_typing`, `sync_now`) and pulls bounded RSS `.js` chunks into <see cref="RssJsLocalCache"/>.
/// - Channel C (Real-Time OSC): runs isolated `/ws/chat-agent` via <see cref="OscChatRealtimeClient"/> +
///   local loopback <see cref="OscChatBridge"/> (with HTTP `/api/agent/chat/sync` fallback when WS is offline).
/// - Single-PC Coexistence: automatically yields companion upload/WS/OSC duties when standalone `VRCXD` is active
///   for the same Cloud origin (continuing RSS cache pulls only) so zero duplicate uploads or port conflicts occur.
/// </summary>
public sealed class SplitSyncCoordinator : IDisposable
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();
    private static readonly Logger SyncLog = LogManager.GetLogger("VRCX.Sync");
    private const int MaxCommandPullLoopsPerCycle = 4;
    private const int MaxScreenshotUploadBytes = 25 * 1024 * 1024;
    private const int MaxUploadedLedgerEntries = 4000;

    private readonly DesktopConfigStore _configStore;
    private readonly RssJsLocalCache _rssCache;
    private readonly LogTailCollector _logCollector;
    private readonly LocalProcessMonitor _processMonitor = new();
    private readonly OscChatBridge _oscBridge;
    private readonly OscChatRealtimeClient _oscRealtimeClient;
    private readonly Func<bool> _standaloneAgentDetector;
    private readonly Func<(bool Ok, string CloudUrl, string DeviceId)> _standaloneAgentSummaryProvider;
    private readonly string? _standaloneAgentCursorPath;
    private readonly IReadOnlyList<string>? _allowedScreenshotRootsOverride;
    private readonly Func<string, bool, bool, int, CancellationToken, Task<(bool Ok, string Message)>> _oscSendChatboxFunc;
    private readonly Func<bool, int, CancellationToken, Task<(bool Ok, string Message)>> _oscSendTypingFunc;
    private readonly string _modeLabel;
    private readonly string _screenshotLedgerPath;
    private readonly object _httpLock = new();
    private readonly object _statusLock = new();
    private readonly object _ledgerLock = new();
    private readonly SemaphoreSlim _cycleGate = new(1, 1);
    private readonly SemaphoreSlim _screenshotGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly List<HttpClient> _retiredHttpClients = new();

    private DesktopConfig _config;
    private DateTime _lastConfigMtimeUtc = DateTime.MinValue;
    private HttpClient _httpClient;
    private readonly DualChannelSyncClient _syncClient;
    private string _httpFingerprint;
    private SyncPluginRuntimeStatus _status;
    private HashSet<string> _uploadedScreenshotIds = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _uploadedScreenshotOrder = new();
    private volatile bool _yieldingToStandaloneAgent;
    private volatile bool _isStandaloneServer;
    private string? _sentState;
    private volatile bool _realtimeStarted;
    private volatile bool _disposed;
    private Task? _oscRealtimeTask;

    public event Action? WorldStateChanged;

    public SplitSyncCoordinator(
        DesktopConfigStore configStore,
        string modeLabel,
        DualChannelSyncClient? injectedClient = null,
        Func<bool>? standaloneAgentDetector = null,
        Func<string, bool, bool, int, CancellationToken, Task<(bool Ok, string Message)>>? oscSendChatboxFunc = null,
        Func<bool, int, CancellationToken, Task<(bool Ok, string Message)>>? oscSendTypingFunc = null,
        Func<(bool Ok, string CloudUrl, string DeviceId)>? standaloneAgentSummaryProvider = null,
        IReadOnlyList<string>? allowedScreenshotRootsOverride = null,
        string? standaloneAgentCursorPath = null)
    {
        _configStore = configStore;
        _modeLabel = modeLabel;
        _standaloneAgentDetector = standaloneAgentDetector ?? DesktopConfigStore.IsStandaloneAgentRunning;
        _standaloneAgentSummaryProvider = standaloneAgentSummaryProvider ?? (() =>
            DesktopConfigStore.TryReadStandaloneAgentSummary(out string u, out string d) ? (true, u, d) : (false, string.Empty, string.Empty));
        _standaloneAgentCursorPath = standaloneAgentCursorPath;
        _allowedScreenshotRootsOverride = allowedScreenshotRootsOverride;
        _oscSendChatboxFunc = oscSendChatboxFunc ?? OscProtocol.SendChatboxInputAsync;
        _oscSendTypingFunc = oscSendTypingFunc ?? OscProtocol.SendChatboxTypingAsync;

        _rssCache = new RssJsLocalCache(configStore.RssCacheDirectory);
        _config = configStore.LoadConfig();
        _isStandaloneServer = _config.IsStandaloneServer;
        _lastConfigMtimeUtc = configStore.GetConfigLastWriteTimeUtc();
        _screenshotLedgerPath = Path.Combine(configStore.PluginStateDirectory, "uploaded-screenshots.json");
        LoadUploadedScreenshotLedger();

        _logCollector = new LogTailCollector(configStore.PluginStateDirectory);
        if (_config.IsConfigured && _config.CanRunSyncKey)
        {
            TrySeedHistoricalOffsetsFromStandaloneAgent();
        }
        _logCollector.ScreenshotCaptured += OnScreenshotCaptured;
        _logCollector.WorldStateChanged += OnLogWorldStateChanged;

        _httpClient = BuildHttpClientSafe(_config);
        _httpFingerprint = BuildProxyFingerprint(_config);
        _syncClient = injectedClient ?? new DualChannelSyncClient(GetActiveHttpClient);

        _oscBridge = new OscChatBridge(OnOscMessageCaptured);
        _oscRealtimeClient = new OscChatRealtimeClient(
            configProvider: BuildRealtimeAgentConfig,
            httpInvokerProvider: GetActiveHttpClient,
            isVrcRunningProvider: () => _processMonitor.IsVrcRunning,
            isOscRelayListeningProvider: () => _oscBridge.IsListening,
            bridge: _oscBridge,
            sendChatboxFunc: _oscSendChatboxFunc,
            sendTypingFunc: _oscSendTypingFunc,
            allowOscListenProvider: () => !_yieldingToStandaloneAgent && _config.CanRunSyncKey && _config.IsConfigured);
        _oscRealtimeClient.StateChanged += OnOscRealtimeStateChanged;

        _status = configStore.LoadPluginStatus();
        lock (_statusLock)
        {
            _status.Pid = Environment.ProcessId;
            _status.Mode = modeLabel;
            _status.Running = true;
            _status.DeviceId = _config.EnsureDeviceId();
        }
        PersistStatusSnapshot();
    }

    public SyncPluginRuntimeStatus CurrentStatus => CloneStatusSnapshot();
    public DesktopConfig CurrentConfig => _config;
    public LogTailCollector LogCollector => _logCollector;
    public OscChatBridge OscBridge => _oscBridge;
    public OscChatRealtimeClient OscRealtimeClient => _oscRealtimeClient;
    public bool IsYieldingToStandaloneAgent => _yieldingToStandaloneAgent;
    public bool IsStandaloneServer => _isStandaloneServer;

    /// <summary>
    /// Computes the next sync loop wait interval in seconds.
    /// Standalone VRCXD-Server disables Cloudflare Workers interval throttling (1s backlog drain, 5s idle/RSS refresh).
    /// Cloudflare Workers preserves strict [30, 3600]s normal interval and stepped fast-drain backoff (5s x 3 -> 15s x 2).
    /// </summary>
    public static int ComputeNextSyncIntervalSeconds(
        DualChannelCycleReport? report,
        int liveQueueBefore,
        int liveQueueAfter,
        int configuredIntervalSeconds,
        bool canRunSyncKey,
        int consecutiveFastDrains,
        out int nextFastDrains)
    {
        if (report?.IsStandaloneServer == true)
        {
            nextFastDrains = 0;
            if (!canRunSyncKey || report.YieldingToStandaloneAgent)
            {
                return 5;
            }
            if (!string.IsNullOrEmpty(report.UploadError) || !string.IsNullOrEmpty(report.PullError))
            {
                return 10;
            }
            if (report.UploadBatches > 0 && liveQueueAfter > 0 && liveQueueAfter < liveQueueBefore)
            {
                return 1;
            }
            return 5;
        }

        int normalSec = Math.Clamp(configuredIntervalSeconds, 30, 3600);
        bool madeLiveDrainProgress =
            report != null &&
            canRunSyncKey &&
            !report.YieldingToStandaloneAgent &&
            string.IsNullOrEmpty(report.UploadError) &&
            string.IsNullOrEmpty(report.PullError) &&
            report.UploadBatches > 0 &&
            liveQueueAfter > 0 &&
            liveQueueAfter < liveQueueBefore;

        if (!madeLiveDrainProgress)
        {
            nextFastDrains = 0;
            return normalSec;
        }

        nextFastDrains = consecutiveFastDrains + 1;
        if (nextFastDrains <= 3) return 5;
        if (nextFastDrains <= 5) return 15;
        return normalSec;
    }

    /// <summary>
    /// Starts the dedicated isolated `/ws/chat-agent` real-time OSC loop for sub-second remote chatbox
    /// delivery and local OSC relay forwarding (zero GameLog coupling, 110s zero-CPU hibernation keepalive).
    /// </summary>
    public void StartCompanionRealtime(CancellationToken ct)
    {
        if (_realtimeStarted)
        {
            return;
        }
        _realtimeStarted = true;
        EvaluateStandaloneAgentYield();
        _oscRealtimeTask = Task.Run(() => _oscRealtimeClient.RunLoopAsync(ct), ct);
    }

    /// <summary>
    /// Lightweight local watch tick (3s while VRChat is running, 10s idle): single Win32 process snapshot
    /// + incremental GameLog tailing so world changes and game start/stop push promptly without waiting for
    /// the full 60s sync interval.
    /// </summary>
    public (bool ProcessStateChanged, bool VrcRunning) PollLocalStateAndLogsOnce()
    {
        ReloadConfig(force: false);
        bool yielding = EvaluateStandaloneAgentYield();
        bool processChanged = _processMonitor.Refresh(_config.ToAgentConfig());
        bool vrcRunning = _processMonitor.IsVrcRunning;

        if (processChanged)
        {
            lock (_statusLock)
            {
                _status.VrcRunning = vrcRunning;
                _status.SteamVrRunning = _processMonitor.IsSteamVrRunning;
                _status.CacheSizeBytes = _processMonitor.CacheSizeBytes;
            }
            PersistStatusSnapshot();
            if (!yielding)
            {
                _oscRealtimeClient.SignalOutboundFlush();
            }
        }

        if (!yielding && _config.IsConfigured && _config.CanRunSyncKey)
        {
            try
            {
                string logDir = ResolveVrChatLogDir(_config);
                if (!string.IsNullOrWhiteSpace(logDir))
                {
                    _logCollector.PollLogDirectory(logDir);
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Incremental LogTailCollector poll failed.");
            }
        }

        return (processChanged, vrcRunning);
    }

    public void ReloadConfig(bool force = false)
    {
        DateTime currentMtime = _configStore.GetConfigLastWriteTimeUtc();
        if (!force && currentMtime != DateTime.MinValue && currentMtime == _lastConfigMtimeUtc)
        {
            return;
        }

        DesktopConfig next = _configStore.LoadConfig();
        _lastConfigMtimeUtc = currentMtime;
        bool authOrOriginChanged =
            !string.Equals(next.CloudUrl, _config.CloudUrl, StringComparison.Ordinal) ||
            !string.Equals(next.SyncSecret, _config.SyncSecret, StringComparison.Ordinal) ||
            !string.Equals(next.CloudAuthMode, _config.CloudAuthMode, StringComparison.Ordinal) ||
            !string.Equals(next.DeviceId, _config.DeviceId, StringComparison.Ordinal) ||
            !string.Equals(next.DeviceName, _config.DeviceName, StringComparison.Ordinal);

        if (authOrOriginChanged) _sentState = null;
        _config = next;
        string fp = BuildProxyFingerprint(next);
        bool proxyChanged = false;
        lock (_httpLock)
        {
            if (!string.Equals(fp, _httpFingerprint, StringComparison.Ordinal))
            {
                // Retire previous HttpClient without immediately disposing it so in-flight uploads/WS never throw ObjectDisposedException.
                _retiredHttpClients.Add(_httpClient);
                _httpClient = BuildHttpClientSafe(next);
                _httpFingerprint = fp;
                proxyChanged = true;
            }
        }

        // Re-evaluate standalone VRCXD yield immediately when CloudUrl/auth changes, and retry one-time
        // historical cursor seeding when CloudUrl/SyncKey becomes configured after initial boot.
        EvaluateStandaloneAgentYield();
        if (_config.IsConfigured && _config.CanRunSyncKey)
        {
            TrySeedHistoricalOffsetsFromStandaloneAgent();
        }

        if (authOrOriginChanged || proxyChanged)
        {
            _oscRealtimeClient.NotifyConfigChanged();
        }
    }

    public async Task<DualChannelCycleReport> RunParallelSyncCycleAsync(CancellationToken ct)
    {
        await _cycleGate.WaitAsync(ct).ConfigureAwait(false);
        long startedAt = Environment.TickCount64;
        try
        {
            ReloadConfig(force: false);
            bool yielding = EvaluateStandaloneAgentYield();
            var report = new DualChannelCycleReport
            {
                SyncIntervalSeconds = _config.SyncIntervalSeconds,
                WebSyncIntervalSeconds = _config.WebSyncIntervalSeconds,
                DeviceId = _config.DeviceId,
                DeviceName = _config.DeviceName,
                YieldingToStandaloneAgent = yielding,
                IsStandaloneServer = _isStandaloneServer
            };
            if (!_config.IsConfigured || !_config.CanRunSyncKey)
            {
                SyncLog.Info("Sync skipped. No active sync configuration.");
                return report;
            }

            SyncLog.Info("Sync started. RssOnly={RssOnly} queued={Queued}", yielding, _logCollector.OfflineQueueCount);
            _processMonitor.Refresh(_config.ToAgentConfig());
            LocalProcessMonitor.ProcessStateSnapshot procSnap = _processMonitor.SnapshotProcessState();
            report.VrcRunning = procSnap.IsVrcRunning;
            report.SteamVrRunning = procSnap.IsSteamVrRunning;

            if (yielding)
            {
                _sentState = null;
                // Standalone VRCXD companion owns GameLog uploads, remote commands & OSC on this PC.
                // Pull RSS manifest/chunks directly without hitting /api/agent/sync/pull so yielded device does not refresh last_seen_at.
                await RunRssOnlyPullChannelAsync(_config, report, ct).ConfigureAwait(false);
                SnapshotOscStatusIntoReport(report);
                UpdateAndPersistStatus(report, startedAt);
                return report;
            }

            // Collect incremental VRChat output_log_*.txt entries before launching parallel channels.
            try
            {
                string logDir = ResolveVrChatLogDir(_config);
                if (!string.IsNullOrWhiteSpace(logDir))
                {
                    _logCollector.PollLogDirectory(logDir);
                }
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "LogTailCollector poll failed.");
            }
            report.LiveQueueBeforeUpload = _logCollector.LiveQueueCount;

            CloudOscRuntimeConfig oscCfg = _oscRealtimeClient.GetRuntimeConfigSnapshot();
            LogTailCollector.LiveRoomSnapshot room = _logCollector.SnapshotLiveRoomState();
            var liveState = new LiveAgentState
            {
                VrcRunning = procSnap.IsVrcRunning,
                VrcStartedAt = procSnap.VrcStartedAtUtc?.ToString("O"),
                SteamVrRunning = procSnap.IsSteamVrRunning,
                SteamVrStartedAt = procSnap.SteamVrStartedAtUtc?.ToString("O"),
                CacheSizeBytes = procSnap.CacheSizeBytes,
                CurrentLocation = procSnap.IsVrcRunning ? room.CurrentLocation : string.Empty,
                CurrentWorldId = procSnap.IsVrcRunning ? room.CurrentWorldId : string.Empty,
                CurrentWorldName = procSnap.IsVrcRunning ? room.CurrentWorldName : string.Empty,
                PlayerCount = procSnap.IsVrcRunning ? room.CurrentPlayerCount : 0,
                CurrentPlayers = procSnap.IsVrcRunning ? room.PlayerDetails : new List<AgentPlayerSnapshot>(),
                AgentVersion = DualChannelSyncClient.PluginVersion,
                MachineName = Environment.MachineName,
                OfflineQueueCount = _logCollector.PendingCount(GameLogUpload.Destination(_config.ToAgentConfig())),
                OscChatSyncEnabled = oscCfg.Enabled,
                OscSendPort = oscCfg.SendPort,
                OscListenEnabled = oscCfg.Enabled && oscCfg.ListenEnabled && _oscBridge.IsListening,
                OscListenPort = oscCfg.ListenPort,
                OscForwardToVrchat = oscCfg.ForwardToVrchat
            };

            // Execute Write (Upload) and Read (Pull + RSS .js Chunks) simultaneously on independent HTTP requests.
            Task uploadTask = RunUploadChannelAsync(_config, liveState, report, ct);
            Task pullTask = RunPullAndRssChannelAsync(_config, procSnap.IsVrcRunning, report, ct);
            await Task.WhenAll(uploadTask, pullTask).ConfigureAwait(false);

            SnapshotOscStatusIntoReport(report);
            UpdateAndPersistStatus(report, startedAt);
            return report;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            SyncLog.Error(ex, "Sync cycle interrupted.");
            throw;
        }
        finally
        {
            _cycleGate.Release();
        }
    }

    private void TrySeedHistoricalOffsetsFromStandaloneAgent()
    {
        try
        {
            // Explicit empty string disables reading the host machine's %LocalAppData%\VRCX-Agent\cursor.json (used by isolated tests).
            if (_standaloneAgentCursorPath != null && _standaloneAgentCursorPath.Length == 0)
            {
                return;
            }
            if (string.IsNullOrWhiteSpace(_config.CloudUrl))
            {
                return;
            }
            var (ok, agentCloudUrl, _) = _standaloneAgentSummaryProvider();
            if (!ok || string.IsNullOrWhiteSpace(agentCloudUrl) ||
                !HmacSigner.IsSameCloudOrigin(agentCloudUrl, _config.CloudUrl))
            {
                return;
            }
            string cursorPath = _standaloneAgentCursorPath ?? string.Empty;
            if (string.IsNullOrWhiteSpace(cursorPath))
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(localAppData))
                {
                    return;
                }
                cursorPath = Path.Combine(localAppData, "VRCX-Agent", "cursor.json");
            }
            _logCollector.TrySeedHistoricalOffsetsFromCursorFile(cursorPath);
        }
        catch
        {
            // Non-fatal: fall back to normal prioritized live-first collection
        }
    }

    internal bool EvaluateStandaloneAgentYield()
    {
        bool nextYield = false;
        if (_standaloneAgentDetector())
        {
            var (ok, agentCloudUrl, _) = _standaloneAgentSummaryProvider();
            if (ok)
            {
                nextYield = string.IsNullOrWhiteSpace(agentCloudUrl) ||
                            string.IsNullOrWhiteSpace(_config.CloudUrl) ||
                            HmacSigner.IsSameCloudOrigin(agentCloudUrl, _config.CloudUrl);
            }
            else
            {
                // Conservative yield when standalone VRCXD mutex is held on this machine so OSC listen ports never clash.
                nextYield = true;
            }
        }

        if (nextYield != _yieldingToStandaloneAgent)
        {
            _yieldingToStandaloneAgent = nextYield;
            if (nextYield)
            {
                _oscBridge.Reconfigure(false, OscProtocol.DefaultOscRelayListenPort, _config.OscSendPort, true);
            }
            _oscRealtimeClient.NotifyConfigChanged();
            Log.Info(nextYield
                ? "Detected standalone VRCXD companion on this PC; built-in SyncPlugin yielding companion/OSC duties and keeping RSS cache active."
                : "Standalone VRCXD companion no longer active; built-in SyncPlugin resuming full companion sync & real-time OSC.");
        }

        return nextYield;
    }

    private AgentConfig BuildRealtimeAgentConfig()
    {
        DesktopConfig cfg = _config;
        if (_yieldingToStandaloneAgent || !cfg.CanRunSyncKey || !cfg.IsConfigured)
        {
            return new AgentConfig { CloudUrl = string.Empty };
        }
        return cfg.ToAgentConfig();
    }

    private async Task RunRssOnlyPullChannelAsync(
        DesktopConfig cfg,
        DualChannelCycleReport report,
        CancellationToken ct)
    {
        try
        {
            // Directly pull RSS manifest/chunks (with built-in unchanged short-circuit) so yielded plugin never refreshes /api/agent/sync/pull last_seen_at.
            RssPullSummary rssRes = await _syncClient
                .PullRssJsToCacheAsync(cfg, _rssCache, knownCloudSyncedAt: null, ct)
                .ConfigureAwait(false);
            report.RssRequests += rssRes.RequestsIssued;
            report.RssCachedChunks = rssRes.CachedChunkCount;
            report.RssSyncedAt = rssRes.SyncedAt;
            if (rssRes.IsStandaloneServer)
            {
                _isStandaloneServer = true;
                report.IsStandaloneServer = true;
                report.SyncIntervalSeconds = 0;
                report.WebSyncIntervalSeconds = 1;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            report.PullError = ex.Message;
            Log.Warn(ex, "RSS-only pull channel failed.");
        }
    }

    private async Task RunUploadChannelAsync(
        DesktopConfig cfg,
        LiveAgentState liveState,
        DualChannelCycleReport report,
        CancellationToken ct)
    {
        try
        {
            // A control pull already refreshes last_seen_at. Skip unchanged empty writes.
            string destination = GameLogUpload.Destination(cfg.ToAgentConfig());
            if (_logCollector.PendingCount(destination, runnableOnly: true) == 0 &&
                _sentState == JsonConvert.SerializeObject(liveState)) return;
            var upload = await _syncClient.UploadGameLogsAsync(_logCollector, cfg, ct, liveState).ConfigureAwait(false);
            report.UploadBatches = upload.Requests;
            report.UploadedEvents = upload.Accepted;
            report.UploadError = upload.Failure?.Message;
            if (upload.IsStandaloneServer)
            {
                _isStandaloneServer = true;
                report.IsStandaloneServer = true;
            }
            if (upload.Failure != null && upload.Failure is not InvalidDataException) return;

            if (upload.Combined != null)
            {
                if (upload.Combined.IsStandaloneServer)
                {
                    _isStandaloneServer = true;
                    report.IsStandaloneServer = true;
                }
                if (!string.IsNullOrWhiteSpace(upload.Combined.DeviceId)) report.DeviceId = upload.Combined.DeviceId;
                if (!string.IsNullOrWhiteSpace(upload.Combined.DeviceName)) report.DeviceName = upload.Combined.DeviceName;
            }
            else
            {
                LogCursorState cursor = _logCollector.SnapshotCursor();
                liveState.OfflineQueueCount = _logCollector.PendingCount(destination);
                var heartbeat = await _syncClient.SendHeartbeatAsync(cfg,
                    liveState.OfflineQueueCount == 0 ? cursor : null, liveState, upload.Requests, ct).ConfigureAwait(false);
                report.UploadBatches++;
                if (heartbeat.IsStandaloneServer)
                {
                    _isStandaloneServer = true;
                    report.IsStandaloneServer = true;
                }
                if (!string.IsNullOrWhiteSpace(heartbeat.DeviceId)) report.DeviceId = heartbeat.DeviceId;
                if (!string.IsNullOrWhiteSpace(heartbeat.DeviceName)) report.DeviceName = heartbeat.DeviceName;
            }
            _sentState = JsonConvert.SerializeObject(liveState);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            report.UploadError = ex.Message;
            Log.Warn(ex, "Upload or state heartbeat failed.");
        }
    }

    private async Task RunPullAndRssChannelAsync(
        DesktopConfig cfg,
        bool vrcRunning,
        DualChannelCycleReport report,
        CancellationToken ct)
    {
        try
        {
            string cloudRssSyncedAt = string.Empty;
            bool chatSessionActive = false;
            var commands = new List<PendingRemoteCommand>();

            for (int loop = 0; loop < MaxCommandPullLoopsPerCycle; loop++)
            {
                ct.ThrowIfCancellationRequested();
                SplitPullResponse pull = await _syncClient.PullControlAsync(cfg, claimCommands: true, ct).ConfigureAwait(false);
                report.PullRequests++;
                bool standalone = pull.IsStandaloneServer;
                _isStandaloneServer = standalone;
                report.IsStandaloneServer = standalone;
                report.SyncIntervalSeconds = SyncScheduleGate.ClampInterval(pull.SyncIntervalSeconds, standalone);
                report.WebSyncIntervalSeconds = standalone
                    ? 1
                    : Math.Clamp(pull.WebSyncIntervalSeconds <= 0 ? 300 : pull.WebSyncIntervalSeconds, 60, 3600);
                chatSessionActive |= pull.ChatSessionActive;
                if (!string.IsNullOrWhiteSpace(pull.DeviceId))
                {
                    report.DeviceId = pull.DeviceId;
                }
                if (!string.IsNullOrWhiteSpace(pull.DeviceName))
                {
                    report.DeviceName = pull.DeviceName;
                }
                if (!string.IsNullOrWhiteSpace(pull.Rss?.SyncedAt))
                {
                    cloudRssSyncedAt = pull.Rss.SyncedAt;
                }
                if (pull.PendingCommands.Count > 0)
                {
                    commands.AddRange(pull.PendingCommands);
                }
                if (!pull.HasMoreCommands)
                {
                    break;
                }
            }

            // Pull cloud data as bounded RSS .js files (single-shot when small, multi-chunk when large).
            if (!string.IsNullOrWhiteSpace(cloudRssSyncedAt))
            {
                RssPullSummary rssRes = await _syncClient.PullRssJsToCacheAsync(cfg, _rssCache, cloudRssSyncedAt, ct)
                    .ConfigureAwait(false);
                report.RssRequests += rssRes.RequestsIssued;
                report.RssCachedChunks = rssRes.CachedChunkCount;
                report.RssSyncedAt = rssRes.SyncedAt;
            }

            foreach (PendingRemoteCommand cmd in commands)
            {
                ct.ThrowIfCancellationRequested();
                CommandExecutionResult execResult = await ExecuteAllowedCommandAsync(cmd, ct).ConfigureAwait(false);
                if (execResult.Status == "failed") Log.Warn(execResult.FailureSummary(cmd.Action));
                report.CommandsExecuted++;
                if (cmd.Action is "send_osc_chatbox" or "send_osc_typing")
                {
                    report.OscCommandsExecuted++;
                }
                try
                {
                    await _syncClient.ReportCommandResultAsync(cfg, execResult, ct).ConfigureAwait(false);
                }
                catch (Exception reportEx)
                {
                    Log.Warn(reportEx, "Failed to report result for command {CmdId}.", cmd.CmdId);
                }
            }

            // Companion HTTP OSC fallback when isolated `/ws/chat-agent` WebSocket is offline.
            bool shouldRunOscHttpFallback = cfg.CanRunSyncKey &&
                !_oscRealtimeClient.IsConnected &&
                (chatSessionActive || _oscBridge.PendingCount > 0);
            if (shouldRunOscHttpFallback)
            {
                await RunOscHttpFallbackBestEffortAsync(cfg, vrcRunning, report, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            report.PullError = ex.Message;
            Log.Warn(ex, "Pull/RSS channel failed.");
        }
    }

    private async Task RunOscHttpFallbackBestEffortAsync(
        DesktopConfig cfg,
        bool vrcRunning,
        DualChannelCycleReport report,
        CancellationToken ct)
    {
        try
        {
            List<OscChatMessageUpload> batch = _oscBridge.PeekBatch(20);
            CloudOscRuntimeConfig rtCfg = _oscRealtimeClient.GetRuntimeConfigSnapshot();
            AgentChatSyncResponse chatRes = await _syncClient
                .SyncChatOscFallbackAsync(cfg, batch, rtCfg, vrcRunning, _oscBridge.IsListening, _oscBridge.LastBindError, ct)
                .ConfigureAwait(false);

            if (batch.Count > 0 && chatRes.Ingested > 0)
            {
                _oscBridge.AcknowledgeBatch(Math.Min(batch.Count, chatRes.Ingested));
            }
            if (!string.IsNullOrWhiteSpace(chatRes.DeviceId))
            {
                report.DeviceId = chatRes.DeviceId;
            }
            if (chatRes.OscConfig != null)
            {
                _oscRealtimeClient.ApplyCloudOscConfig(
                    chatRes.OscConfig.Enabled,
                    chatRes.OscConfig.SendPort,
                    chatRes.OscConfig.ListenEnabled,
                    chatRes.OscConfig.ListenPort,
                    chatRes.OscConfig.ForwardToVrchat);
            }
            foreach (PendingRemoteCommand cmd in chatRes.PendingCommands)
            {
                ct.ThrowIfCancellationRequested();
                // Defense in depth: HTTP OSC chat fallback only executes isolated OSC actions.
                if (!string.Equals(cmd.Action, "send_osc_chatbox", StringComparison.Ordinal) &&
                    !string.Equals(cmd.Action, "send_osc_typing", StringComparison.Ordinal))
                {
                    continue;
                }
                CommandExecutionResult res = await ExecuteAllowedCommandAsync(cmd, ct).ConfigureAwait(false);
                if (res.Status == "failed") Log.Warn(res.FailureSummary(cmd.Action));
                report.CommandsExecuted++;
                report.OscCommandsExecuted++;
                try
                {
                    await _syncClient.ReportCommandResultAsync(cfg, res, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "Failed to report OSC fallback command result for {CmdId}.", cmd.CmdId);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Log.Debug(ex, "HTTP OSC chat fallback skipped/failed.");
        }
    }

    internal async Task<CommandExecutionResult> ExecuteAllowedCommandAsync(PendingRemoteCommand cmd, CancellationToken ct)
    {
        var (valid, validationErr) = CommandValidator.ValidateRemoteCommand(cmd.Action, cmd.Params);
        if (!valid)
        {
            Log.Warn("Remote command rejected by action or parameter validation.");
            return new CommandExecutionResult
            {
                CmdId = cmd.CmdId,
                Status = "failed",
                Message = validationErr
            };
        }

        try
        {
            switch (cmd.Action)
            {
                case "sync_now":
                    return new CommandExecutionResult { CmdId = cmd.CmdId, Status = "succeeded", Message = "Sync acknowledged" };

                case "launch_vrc":
                    return ExecuteLaunchVrChat(cmd.CmdId, cmd.Params);

                case "quit_vrc":
                    return ExecuteQuitVrChat(cmd.CmdId);

                case "clear_cache":
                {
                    string scope = GetParamString(cmd.Params, "scope", "all");
                    string itemId = GetParamString(cmd.Params, "id");
                    string variant = GetParamString(cmd.Params, "variant");
                    string cacheDir = CommandValidator.ResolveVrChatCacheDirectory(_config.VrChatLogDirectory);
                    return CommandValidator.ClearVrChatCacheInDirectory(
                        cmd.CmdId,
                        cacheDir,
                        scope,
                        itemId,
                        variant,
                        (ex, dir) => Log.Debug(ex, "Skipped locked VRChat cache folder {Dir}", dir));
                }

                case "send_vr_notify":
                    return await ExecuteSendVrNotifyAsync(cmd.CmdId, cmd.Params, ct).ConfigureAwait(false);

                case "send_osc_chatbox":
                case "send_osc_typing":
                {
                    var (ok, message) = await _oscRealtimeClient
                        .ExecuteOscOnlyActionAsync(cmd.Action, cmd.Params, ct)
                        .ConfigureAwait(false);
                    return new CommandExecutionResult
                    {
                        CmdId = cmd.CmdId,
                        Status = ok ? "succeeded" : "failed",
                        Message = message
                    };
                }

                default:
                    return new CommandExecutionResult
                    {
                        CmdId = cmd.CmdId,
                        Status = "failed",
                        Message = $"Action '{cmd.Action}' is not supported by built-in sync plugin."
                    };
            }
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Remote command execution failed.");
            return new CommandExecutionResult
            {
                CmdId = cmd.CmdId,
                Status = "failed",
                Message = ex.Message
            };
        }
    }

    private CommandExecutionResult ExecuteLaunchVrChat(string cmdId, Dictionary<string, object?> parameters)
    {
        string launchUrl = GetParamString(parameters, "launchUrl").Trim();
        if (!CommandValidator.IsValidLaunchUrl(launchUrl))
        {
            return new CommandExecutionResult { CmdId = cmdId, Status = "failed", Message = "Invalid vrchat://launch URL." };
        }

        if (!OperatingSystem.IsWindows())
        {
            return new CommandExecutionResult { CmdId = cmdId, Status = "succeeded", Message = "Simulated VRChat launch (non-Windows)" };
        }

        bool isRunning = LocalProcessMonitor.ScanTargetProcessIds().VrcPids.Count > 0;
        string effectiveUrl = isRunning && !launchUrl.Contains("attach=", StringComparison.OrdinalIgnoreCase)
            ? launchUrl + "&attach=1"
            : launchUrl;

        string? vrcExe = ResolveVrChatExecutablePath();
        if (!string.IsNullOrEmpty(vrcExe) && File.Exists(vrcExe))
        {
            var psi = new ProcessStartInfo
            {
                FileName = vrcExe,
                UseShellExecute = false,
                CreateNoWindow = false,
                WorkingDirectory = Path.GetDirectoryName(vrcExe) ?? Environment.CurrentDirectory
            };
            psi.ArgumentList.Add(effectiveUrl);
            if (!isRunning && GetParamBool(parameters, "desktopMode", false))
            {
                psi.ArgumentList.Add("--no-vr");
            }
            using Process? proc = Process.Start(psi);
            return new CommandExecutionResult
            {
                CmdId = cmdId,
                Status = proc != null ? "succeeded" : "failed",
                Message = proc != null ? $"Launched VRChat (PID {proc.Id})" : "Process.Start returned null"
            };
        }

        using Process? uriProc = Process.Start(new ProcessStartInfo(effectiveUrl) { UseShellExecute = true });
        return new CommandExecutionResult { CmdId = cmdId, Status = "succeeded", Message = "Launched VRChat URI" };
    }

    private static CommandExecutionResult ExecuteQuitVrChat(string cmdId)
    {
        int closed = 0;
        if (OperatingSystem.IsWindows())
        {
            var (vrcPids, _) = LocalProcessMonitor.ScanTargetProcessIds();
            foreach (int pid in vrcPids)
            {
                try
                {
                    using Process proc = Process.GetProcessById(pid);
                    if (!proc.CloseMainWindow())
                    {
                        proc.Kill(entireProcessTree: false);
                    }
                    else if (!proc.WaitForExit(4000))
                    {
                        proc.Kill(entireProcessTree: false);
                    }
                    closed++;
                }
                catch
                {
                    // Process already exited or elevated
                }
            }
        }
        return new CommandExecutionResult
        {
            CmdId = cmdId,
            Status = "succeeded",
            Message = closed > 0 ? $"Closed {closed} VRChat process(es)" : "VRChat was not running"
        };
    }

    private static async Task<CommandExecutionResult> ExecuteSendVrNotifyAsync(
        string cmdId,
        Dictionary<string, object?> parameters,
        CancellationToken ct)
    {
        string target = GetParamString(parameters, "target").ToLowerInvariant();
        string title = GetParamString(parameters, "title", "云VRCXD");
        string body = GetParamString(parameters, "content");
        if (string.IsNullOrEmpty(body))
        {
            body = GetParamString(parameters, "body");
        }
        float timeout = GetParamFloat(parameters, "timeout", 3.0f);
        float opacity = GetParamFloat(parameters, "opacity", 1.0f);

        bool sent;
        if (target == "ovrtoolkit")
        {
            bool hudNotification = GetParamBool(parameters, "hudNotification", true);
            bool wristNotification = GetParamBool(parameters, "wristNotification", false);
            string iconBase64 = GetParamString(parameters, "image");
            if (string.IsNullOrWhiteSpace(iconBase64))
            {
                iconBase64 = GetParamString(parameters, "icon");
            }
            sent = await VrNotificationSender
                .SendOvrToolkitAsync(title, body, ct, hudNotification: hudNotification, wristNotification: wristNotification, iconBase64: iconBase64)
                .ConfigureAwait(false);
        }
        else
        {
            sent = await VrNotificationSender.SendXsOverlayAsync(title, body, timeout, opacity).ConfigureAwait(false);
        }

        return new CommandExecutionResult
        {
            CmdId = cmdId,
            Status = sent ? "succeeded" : "failed",
            Message = sent
                ? $"Dispatched VR notification via {(target == "ovrtoolkit" ? "OVRToolkit" : "XSOverlay")}"
                : "VR overlay unreachable"
        };
    }

    private void SnapshotOscStatusIntoReport(DualChannelCycleReport report)
    {
        CloudOscRuntimeConfig rtCfg = _oscRealtimeClient.GetRuntimeConfigSnapshot();
        report.OscRealtimeConnected = _oscRealtimeClient.IsConnected;
        report.OscListening = rtCfg.Enabled && rtCfg.ListenEnabled && _oscBridge.IsListening;
        report.OscListenError = _oscBridge.LastBindError;
    }

    private SyncPluginRuntimeStatus CloneStatusSnapshot()
    {
        lock (_statusLock)
        {
            return new SyncPluginRuntimeStatus
            {
                Pid = _status.Pid,
                Mode = _status.Mode,
                Running = _status.Running,
                DeviceId = _status.DeviceId,
                LastUploadAt = _status.LastUploadAt,
                LastGameLogUploadAt = _status.LastGameLogUploadAt,
                TotalUploadedEvents = _status.TotalUploadedEvents,
                LastPullAt = _status.LastPullAt,
                LastRssSyncedAt = _status.LastRssSyncedAt,
                LastUploadBatches = _status.LastUploadBatches,
                LastUploadedEvents = _status.LastUploadedEvents,
                RssCachedChunks = _status.RssCachedChunks,
                SyncIntervalSeconds = _status.SyncIntervalSeconds,
                WebSyncIntervalSeconds = _status.WebSyncIntervalSeconds,
                DeviceName = _status.DeviceName,
                LastError = _status.LastError,
                VrcRunning = _status.VrcRunning,
                SteamVrRunning = _status.SteamVrRunning,
                CacheSizeBytes = _status.CacheSizeBytes,
                OscEnabled = _status.OscEnabled,
                OscRealtimeConnected = _status.OscRealtimeConnected,
                OscListening = _status.OscListening,
                OscSendPort = _status.OscSendPort,
                OscListenPort = _status.OscListenPort,
                OscListenError = _status.OscListenError,
                YieldingToStandaloneAgent = _status.YieldingToStandaloneAgent,
                ScreenshotsUploaded = _status.ScreenshotsUploaded
            };
        }
    }

    private void PersistStatusSnapshot()
    {
        try
        {
            SyncPluginRuntimeStatus snapshot = CloneStatusSnapshot();
            _configStore.SavePluginStatus(snapshot);
        }
        catch
        {
            // Non-fatal status persist error
        }
    }

    private void UpdateAndPersistStatus(DualChannelCycleReport report, long startedAt)
    {
        SyncLog.Info("Cycle finished. ElapsedMs={ElapsedMs} uploadException={UploadException} pullFailed={PullFailed} pulls={Pulls} RSS={Rss} cached={Cached} commands={Commands} queued={Queued}",
            Environment.TickCount64 - startedAt, report.UploadError != null, report.PullError != null,
            report.PullRequests, report.RssRequests, report.RssCachedChunks, report.CommandsExecuted, _logCollector.OfflineQueueCount);
        string nowIso = DateTimeOffset.UtcNow.ToString("O");
        CloudOscRuntimeConfig rtCfg = _oscRealtimeClient.GetRuntimeConfigSnapshot();
        LocalProcessMonitor.ProcessStateSnapshot procSnap = _processMonitor.SnapshotProcessState();

        lock (_statusLock)
        {
            _status.Pid = Environment.ProcessId;
            _status.Mode = _modeLabel;
            _status.Running = true;
            if (!string.IsNullOrWhiteSpace(report.DeviceId))
            {
                _status.DeviceId = report.DeviceId.Trim();
            }
            if (string.IsNullOrEmpty(report.UploadError) && report.UploadBatches > 0)
            {
                _status.LastUploadAt = nowIso;
                _status.LastUploadBatches = report.UploadBatches;
                _status.LastUploadedEvents = report.UploadedEvents;
            }
            if (report.UploadedEvents > 0)
            {
                _status.LastGameLogUploadAt = nowIso;
                _status.TotalUploadedEvents += report.UploadedEvents;
            }
            if (string.IsNullOrEmpty(report.PullError) && report.PullRequests > 0)
            {
                _status.LastPullAt = nowIso;
            }
            if (!string.IsNullOrWhiteSpace(report.RssSyncedAt))
            {
                _status.LastRssSyncedAt = report.RssSyncedAt;
            }
            if (report.RssCachedChunks > 0)
            {
                _status.RssCachedChunks = report.RssCachedChunks;
            }
            _status.SyncIntervalSeconds = report.SyncIntervalSeconds;
            _status.WebSyncIntervalSeconds = report.WebSyncIntervalSeconds;
            if (!string.IsNullOrWhiteSpace(report.DeviceName))
            {
                _status.DeviceName = report.DeviceName;
            }
            _status.VrcRunning = procSnap.IsVrcRunning;
            _status.SteamVrRunning = procSnap.IsSteamVrRunning;
            _status.CacheSizeBytes = procSnap.CacheSizeBytes;
            _status.OscEnabled = rtCfg.Enabled;
            _status.OscRealtimeConnected = _oscRealtimeClient.IsConnected;
            _status.OscListening = rtCfg.Enabled && rtCfg.ListenEnabled && _oscBridge.IsListening;
            _status.OscSendPort = rtCfg.SendPort;
            _status.OscListenPort = rtCfg.ListenPort;
            _status.OscListenError = _oscBridge.LastBindError;
            _status.YieldingToStandaloneAgent = _yieldingToStandaloneAgent;

            string? combinedError = report.UploadError ?? report.PullError;
            _status.LastError = combinedError ?? string.Empty;
        }
        PersistStatusSnapshot();

        bool deviceIdUpdated = !string.IsNullOrWhiteSpace(report.DeviceId) &&
            !string.Equals(_config.DeviceId, report.DeviceId.Trim(), StringComparison.Ordinal);
        bool deviceNameUpdated = !string.IsNullOrWhiteSpace(report.DeviceName) &&
            !string.Equals(_config.DeviceName, report.DeviceName.Trim(), StringComparison.Ordinal);

        if (_config.SyncIntervalSeconds != report.SyncIntervalSeconds ||
            _config.WebSyncIntervalSeconds != report.WebSyncIntervalSeconds ||
            _config.IsStandaloneServer != report.IsStandaloneServer ||
            deviceIdUpdated ||
            deviceNameUpdated)
        {
            try
            {
                // Always reload latest disk config before patching to avoid overwriting concurrent desktop UI edits (theme/proxy/mode).
                DesktopConfig latest = _configStore.LoadConfig();
                bool sameOriginAndKey =
                    string.Equals(latest.CloudUrl?.Trim(), _config.CloudUrl?.Trim(), StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(latest.SyncSecret?.Trim(), _config.SyncSecret?.Trim(), StringComparison.Ordinal);
                if (sameOriginAndKey)
                {
                    latest.SyncIntervalSeconds = report.SyncIntervalSeconds;
                    latest.WebSyncIntervalSeconds = report.WebSyncIntervalSeconds;
                    latest.IsStandaloneServer = report.IsStandaloneServer;
                    if (deviceIdUpdated)
                    {
                        latest.DeviceId = report.DeviceId.Trim();
                    }
                    if (deviceNameUpdated)
                    {
                        latest.DeviceName = report.DeviceName.Trim();
                    }
                    _configStore.SaveConfig(latest);
                    _config = latest;
                    _lastConfigMtimeUtc = _configStore.GetConfigLastWriteTimeUtc();
                }
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "Failed to save cloud schedule or device settings.");
            }
            if (deviceIdUpdated)
            {
                _oscRealtimeClient.NotifyConfigChanged();
            }
        }
    }

    private void OnOscMessageCaptured()
    {
        _oscRealtimeClient.SignalOutboundFlush();
    }

    private void OnOscRealtimeStateChanged()
    {
        try
        {
            CloudOscRuntimeConfig rtCfg = _oscRealtimeClient.GetRuntimeConfigSnapshot();
            lock (_statusLock)
            {
                _status.OscEnabled = rtCfg.Enabled;
                _status.OscRealtimeConnected = _oscRealtimeClient.IsConnected;
                _status.OscListening = rtCfg.Enabled && rtCfg.ListenEnabled && _oscBridge.IsListening;
                _status.OscSendPort = rtCfg.SendPort;
                _status.OscListenPort = rtCfg.ListenPort;
                _status.OscListenError = _oscBridge.LastBindError;
                _status.YieldingToStandaloneAgent = _yieldingToStandaloneAgent;
            }
            PersistStatusSnapshot();
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Failed to persist background OSC status.");
        }
    }

    private void OnLogWorldStateChanged()
    {
        try
        {
            WorldStateChanged?.Invoke();
        }
        catch
        {
            // Ignore listener exceptions
        }
    }

    private void OnScreenshotCaptured(GameLogEventItem item)
    {
        if (_disposed || string.IsNullOrWhiteSpace(item.LocalScreenshotPath))
        {
            return;
        }
        if (!_config.WritePngMetadata && !_config.AutoUploadScreenshots)
        {
            return;
        }
        string localPath = item.LocalScreenshotPath.Trim();
        if (!IsSafeLocalVrChatScreenshotPath(localPath))
        {
            Log.Warn("Rejected untrusted screenshot path from VRChat log: {Path}", localPath);
            return;
        }
        LogTailCollector.LiveRoomSnapshot? room = item.CapturedRoomSnapshot ?? _logCollector.SnapshotLiveRoomState();
        string takenAtIso = string.IsNullOrWhiteSpace(item.CreatedAt) ? DateTimeOffset.UtcNow.ToString("O") : item.CreatedAt;
        CancellationToken ct = _disposeCts.Token;

        _ = Task.Run(async () =>
        {
            bool gateAcquired = false;
            try
            {
                // Serialize screenshot post-processing so burst captures never spike LOH with concurrent 25 MiB reads.
                await _screenshotGate.WaitAsync(ct).ConfigureAwait(false);
                gateAcquired = true;

                // Brief grace delay so VRChat finishes flushing & closing the PNG file handle.
                await Task.Delay(350, ct).ConfigureAwait(false);
                if (!IsSafeLocalVrChatScreenshotPath(localPath))
                {
                    return;
                }
                if (_config.WritePngMetadata && !_yieldingToStandaloneAgent && LightweightPngMetadataWriter.TryWriteVrcxMetadata(localPath, room))
                {
                    Log.Debug("Embedded VRCX PNG metadata into {Path}", localPath);
                }

                if (_config.AutoUploadScreenshots && !_yieldingToStandaloneAgent && _config.CanRunSyncKey && _config.IsConfigured)
                {
                    await TryUploadScreenshotLightweightAsync(localPath, takenAtIso, room, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { /* shutting down */ }
            catch (Exception ex)
            {
                Log.Debug(ex, "Screenshot post-processing skipped for {Path}", localPath);
            }
            finally
            {
                if (gateAcquired)
                {
                    try { _screenshotGate.Release(); } catch { /* ignore */ }
                }
            }
        });
    }

    internal bool IsSafeLocalVrChatScreenshotPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return false;
        string trimmed = rawPath.Trim();
        // Block UNC paths (\\host\share -> prevents NTLMv2 SMB leak), Win32 device paths (\\?\, \\.\), and traversal segments.
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }
        string ext = Path.GetExtension(trimmed).ToLowerInvariant();
        if (ext is not (".png" or ".jpg" or ".jpeg" or ".webp")) return false;
        if (!Path.IsPathFullyQualified(trimmed)) return false;

        string fullPath;
        try { fullPath = Path.GetFullPath(trimmed); }
        catch { return false; }

        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal)) return false;

        // Verify file resides inside an allowed VRChat Pictures root (or test-injected root).
        IReadOnlyList<string> roots = _allowedScreenshotRootsOverride ?? ResolveAllowedVrChatScreenshotRoots();
        string? matchedNormRoot = null;
        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (string root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            try
            {
                string normRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (fullPath.StartsWith(normRoot, cmp))
                {
                    matchedNormRoot = normRoot;
                    break;
                }
            }
            catch { /* ignore invalid root */ }
        }
        if (matchedNormRoot == null) return false;

        // Reject reparse points / symlinks on file and every ancestor directory up to the matched allowed root.
        try
        {
            if (File.Exists(fullPath) && (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }
            string rootTrimmed = matchedNormRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string? dir = Path.GetDirectoryName(fullPath);
            while (!string.IsNullOrEmpty(dir))
            {
                if (Directory.Exists(dir) && (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }
                if (string.Equals(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), rootTrimmed, cmp))
                {
                    break;
                }
                string? parent = Path.GetDirectoryName(dir);
                if (string.Equals(parent, dir, cmp)) break;
                dir = parent;
            }
        }
        catch { return false; }

        return true;
    }

    private List<string> ResolveAllowedVrChatScreenshotRoots()
    {
        var roots = new List<string>(2);
        try
        {
            string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            if (!string.IsNullOrWhiteSpace(pictures))
            {
                roots.Add(Path.Combine(pictures, "VRChat"));
            }
        }
        catch { /* ignore */ }

        try
        {
            string logDir = ResolveVrChatLogDir(_config);
            if (!string.IsNullOrWhiteSpace(logDir))
            {
                string vrcCfgPath = Path.Combine(logDir, "config.json");
                if (File.Exists(vrcCfgPath))
                {
                    var jo = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(vrcCfgPath, Encoding.UTF8));
                    string? customPic = jo.Value<string>("picture_output_folder")?.Trim();
                    if (!string.IsNullOrWhiteSpace(customPic) &&
                        !customPic.StartsWith(@"\\", StringComparison.Ordinal) &&
                        Path.IsPathFullyQualified(customPic))
                    {
                        roots.Add(customPic);
                    }
                }
            }
        }
        catch { /* ignore invalid VRChat config.json */ }

        return roots;
    }

    internal async Task<bool> TryUploadScreenshotLightweightAsync(
        string localPath,
        string takenAtIso,
        LogTailCollector.LiveRoomSnapshot? room,
        CancellationToken ct)
    {
        if (!IsSafeLocalVrChatScreenshotPath(localPath) || !File.Exists(localPath))
        {
            return false;
        }
        var fi = new FileInfo(localPath);
        if (fi.Length < 128 || fi.Length > MaxScreenshotUploadBytes)
        {
            return false;
        }

        byte[] bytes = await File.ReadAllBytesAsync(localPath, ct).ConfigureAwait(false);
        if (!IsImageFileComplete(localPath, bytes))
        {
            return false;
        }

        string screenshotId = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant().Substring(0, 32);
        lock (_ledgerLock)
        {
            if (_uploadedScreenshotIds.Contains(screenshotId))
            {
                return false;
            }
        }

        string ext = Path.GetExtension(localPath).ToLowerInvariant();
        string contentType = ext switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            _ => "image/png"
        };

        var players = new List<Dictionary<string, string>>();
        if (room?.PlayerDetails != null)
        {
            foreach (AgentPlayerSnapshot p in room.PlayerDetails)
            {
                players.Add(new Dictionary<string, string>
                {
                    ["id"] = p.UserId ?? string.Empty,
                    ["displayName"] = p.DisplayName ?? string.Empty
                });
            }
        }

        var meta = new ScreenshotMetaPayload
        {
            TakenAt = takenAtIso,
            LocalFilename = Path.GetFileName(localPath),
            WorldId = room?.CurrentWorldId ?? string.Empty,
            WorldName = room?.CurrentWorldName ?? string.Empty,
            InstanceId = room?.CurrentLocation ?? string.Empty,
            Players = players
        };

        var (uploaded, r2Stored, _, _) = await _syncClient
            .UploadRawScreenshotAsync(_config, screenshotId, bytes, contentType, meta, ct)
            .ConfigureAwait(false);

        if (uploaded && r2Stored)
        {
            MarkScreenshotUploaded(screenshotId);
            lock (_statusLock)
            {
                _status.ScreenshotsUploaded++;
            }
            PersistStatusSnapshot();
            return true;
        }

        SyncLog.Warn("Screenshot upload not stored. Uploaded={Uploaded} r2Stored={Stored}", uploaded, r2Stored);
        return false;
    }

    private static bool IsImageFileComplete(string path, byte[] bytes)
    {
        if (bytes.Length < 16) return false;
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".png")
        {
            // Strict 8-byte PNG signature + exact 12-byte canonical IEND chunk (00 00 00 00 49 45 4E 44 AE 42 60 82).
            if (bytes.Length < 33) return false;
            bool pngHead = bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
                           bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;
            if (!pngHead) return false;
            int n = bytes.Length;
            return bytes[n - 12] == 0x00 && bytes[n - 11] == 0x00 && bytes[n - 10] == 0x00 && bytes[n - 9] == 0x00 &&
                   bytes[n - 8] == (byte)'I' && bytes[n - 7] == (byte)'E' && bytes[n - 6] == (byte)'N' && bytes[n - 5] == (byte)'D' &&
                   bytes[n - 4] == 0xAE && bytes[n - 3] == 0x42 && bytes[n - 2] == 0x60 && bytes[n - 1] == 0x82;
        }
        if (ext is ".jpg" or ".jpeg")
        {
            return bytes[0] == 0xFF && bytes[1] == 0xD8 &&
                   bytes[^2] == 0xFF && bytes[^1] == 0xD9;
        }
        if (ext == ".webp")
        {
            if (bytes.Length < 20) return false;
            bool webpHead = bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
                            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P';
            if (!webpHead) return false;
            uint riffSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4));
            return (long)riffSize + 8L <= bytes.Length;
        }
        return false;
    }

    private void LoadUploadedScreenshotLedger()
    {
        lock (_ledgerLock)
        {
            try
            {
                if (!File.Exists(_screenshotLedgerPath)) return;
                var list = JsonConvert.DeserializeObject<List<string>>(File.ReadAllText(_screenshotLedgerPath, Encoding.UTF8));
                if (list != null)
                {
                    _uploadedScreenshotOrder = new List<string>(list.Count);
                    _uploadedScreenshotIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string id in list)
                    {
                        if (!string.IsNullOrWhiteSpace(id) && _uploadedScreenshotIds.Add(id))
                        {
                            _uploadedScreenshotOrder.Add(id);
                        }
                    }
                }
            }
            catch
            {
                _uploadedScreenshotIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _uploadedScreenshotOrder = new List<string>();
            }
        }
    }

    private void MarkScreenshotUploaded(string screenshotId)
    {
        lock (_ledgerLock)
        {
            if (!_uploadedScreenshotIds.Add(screenshotId)) return;
            _uploadedScreenshotOrder.Add(screenshotId);
            if (_uploadedScreenshotOrder.Count > MaxUploadedLedgerEntries)
            {
                int removeCount = _uploadedScreenshotOrder.Count - (MaxUploadedLedgerEntries / 2);
                for (int i = 0; i < removeCount; i++)
                {
                    _uploadedScreenshotIds.Remove(_uploadedScreenshotOrder[i]);
                }
                _uploadedScreenshotOrder.RemoveRange(0, removeCount);
            }
            try
            {
                string tmp = _screenshotLedgerPath + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(_uploadedScreenshotOrder), Encoding.UTF8);
                File.Move(tmp, _screenshotLedgerPath, overwrite: true);
            }
            catch
            {
                // Ignore best-effort ledger write error
            }
        }
    }

    private static string ResolveVrChatLogDir(DesktopConfig cfg)
    {
        return string.IsNullOrWhiteSpace(cfg.VrChatLogDirectory)
            ? LogTailCollector.ResolveDefaultVrChatLogDirectory()
            : cfg.VrChatLogDirectory.Trim();
    }

    private static string? ResolveVrChatExecutablePath()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            string? rawCmd;
            using (RegistryKey? hkcrKey = Registry.ClassesRoot.OpenSubKey(@"VRChat\shell\open\command"))
            {
                rawCmd = hkcrKey?.GetValue(null) as string;
            }
            if (rawCmd == null)
            {
                using RegistryKey? hkcuKey = Registry.CurrentUser.OpenSubKey(@"Software\Classes\VRChat\shell\open\command");
                rawCmd = hkcuKey?.GetValue(null) as string;
            }
            string? fromProtocol = ExtractExeFromShellCommand(rawCmd);
            if (!string.IsNullOrEmpty(fromProtocol) && File.Exists(fromProtocol))
            {
                return fromProtocol;
            }
        }
        catch { /* ignore */ }

        try
        {
            using RegistryKey? steamKey = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (steamKey?.GetValue("SteamPath") is string steamPath && !string.IsNullOrWhiteSpace(steamPath))
            {
                string root = steamPath.Replace('/', Path.DirectorySeparatorChar);
                string launchExe = Path.Combine(root, "steamapps", "common", "VRChat", "launch.exe");
                if (File.Exists(launchExe)) return launchExe;
                string vrcExe = Path.Combine(root, "steamapps", "common", "VRChat", "VRChat.exe");
                if (File.Exists(vrcExe)) return vrcExe;
            }
        }
        catch { /* ignore */ }

        return null;
    }

    private static string? ExtractExeFromShellCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        string trimmed = command.Trim();
        if (trimmed.StartsWith('"'))
        {
            int endQuote = trimmed.IndexOf('"', 1);
            return endQuote > 1 ? trimmed[1..endQuote] : null;
        }
        int spaceIdx = trimmed.IndexOf(' ');
        return spaceIdx > 0 ? trimmed[..spaceIdx] : trimmed;
    }

    private static string GetParamString(Dictionary<string, object?> dict, string key, string fallback = "")
        => dict.TryGetValue(key, out object? val) && val != null ? Convert.ToString(val) ?? fallback : fallback;

    private static bool GetParamBool(Dictionary<string, object?> dict, string key, bool fallback)
    {
        if (!dict.TryGetValue(key, out object? val) || val == null) return fallback;
        return val is bool b ? b : bool.TryParse(Convert.ToString(val), out bool parsed) ? parsed : fallback;
    }

    private static float GetParamFloat(Dictionary<string, object?> dict, string key, float fallback)
    {
        if (!dict.TryGetValue(key, out object? val) || val == null) return fallback;
        return float.TryParse(
            Convert.ToString(val, System.Globalization.CultureInfo.InvariantCulture),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out float parsed) ? parsed : fallback;
    }

    public void MarkStopped()
    {
        lock (_statusLock)
        {
            _status.Running = false;
            _status.OscRealtimeConnected = false;
            _status.OscListening = false;
        }
        PersistStatusSnapshot();
    }

    private HttpClient GetActiveHttpClient()
    {
        lock (_httpLock)
        {
            return _httpClient;
        }
    }

    private static HttpClient BuildHttpClientSafe(DesktopConfig cfg)
    {
        try
        {
            return BuildHttpClient(cfg);
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Invalid proxy configuration in SyncPlugin; falling back to direct HTTPS connection.");
            var fallbackHandler = ProxyHttpClientFactory.CreateHandler(proxyEnabled: false, proxyAddress: string.Empty, TimeSpan.FromSeconds(15));
            fallbackHandler.AllowAutoRedirect = false;
            fallbackHandler.UseCookies = false;
            return new HttpClient(fallbackHandler, disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(25)
            };
        }
    }

    private static HttpClient BuildHttpClient(DesktopConfig cfg)
    {
        var handler = ProxyHttpClientFactory.CreateHandler(cfg.ProxyEnabled, cfg.ProxyAddress, TimeSpan.FromSeconds(15));
        handler.AllowAutoRedirect = false;
        handler.UseCookies = false;
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
    }

    private static string BuildProxyFingerprint(DesktopConfig cfg)
    {
        return $"{cfg.ProxyEnabled}|{cfg.ProxyAddress?.Trim()}";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _disposeCts.Cancel(); } catch { /* ignore */ }
        _logCollector.ScreenshotCaptured -= OnScreenshotCaptured;
        _logCollector.WorldStateChanged -= OnLogWorldStateChanged;
        _oscRealtimeClient.StateChanged -= OnOscRealtimeStateChanged;
        _oscRealtimeClient.Dispose();
        _oscBridge.Dispose();
        MarkStopped();
        _cycleGate.Dispose();
        _screenshotGate.Dispose();
        try { _disposeCts.Dispose(); } catch { /* ignore */ }
        lock (_httpLock)
        {
            try { _httpClient.Dispose(); } catch { /* ignore */ }
            foreach (HttpClient retired in _retiredHttpClients)
            {
                try { retired.Dispose(); } catch { /* ignore */ }
            }
            _retiredHttpClients.Clear();
        }
    }
}
