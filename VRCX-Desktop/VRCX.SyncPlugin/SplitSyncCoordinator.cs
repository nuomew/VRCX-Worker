using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NLog;
using VRCX.Agent.Core;
using VRCX.Desktop.Shared;

namespace VRCX.SyncPlugin;

public sealed class DualChannelCycleReport
{
    public int UploadBatches { get; set; }
    public int UploadedEvents { get; set; }
    public int PullRequests { get; set; }
    public int RssRequests { get; set; }
    public int RssCachedChunks { get; set; }
    public string RssSyncedAt { get; set; } = string.Empty;
    public int CommandsExecuted { get; set; }
    public int SyncIntervalSeconds { get; set; } = AgentConfig.DefaultSyncIntervalSeconds;
    public int WebSyncIntervalSeconds { get; set; } = 300;
    public string DeviceName { get; set; } = string.Empty;
    public string? UploadError { get; set; }
    public string? PullError { get; set; }
}

/// <summary>
/// Coordinates parallel write-upload & read-pull execution on every sync tick:
/// - Channel A (Upload): slices local VRChat GameLog queue into <=20-event / <=24 KiB chunks (<10ms/req)
///   and sends them to `POST /api/agent/sync/upload`.
/// - Channel B (Pull): concurrently executes `GET /api/agent/sync/pull` (draining up to 5 commands/req)
///   and pulls bounded RSS `.js` chunks into <see cref="RssJsLocalCache"/> so `VRCX.Desktop` opens instantaneously.
/// </summary>
public sealed class SplitSyncCoordinator : IDisposable
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();
    private const int MaxUploadBatchesPerCycle = 12;
    private const int MaxCommandPullLoopsPerCycle = 4;

    private static readonly Regex SafeVrcLaunchRegex = new(
        @"^vrchat://launch\?[A-Za-z0-9_~().&=%:-]{5,480}$",
        RegexOptions.Compiled);

    private readonly DesktopConfigStore _configStore;
    private readonly RssJsLocalCache _rssCache;
    private readonly LogTailCollector _logCollector;
    private readonly string _modeLabel;
    private readonly object _httpLock = new();
    private readonly SemaphoreSlim _cycleGate = new(1, 1);

    private DesktopConfig _config;
    private HttpClient _httpClient;
    private readonly DualChannelSyncClient _syncClient;
    private string _httpFingerprint;
    private SyncPluginRuntimeStatus _status;
    private DateTimeOffset? _lastVrcStartUtc;
    private DateTimeOffset? _lastSteamStartUtc;

    public SplitSyncCoordinator(
        DesktopConfigStore configStore,
        string modeLabel,
        DualChannelSyncClient? injectedClient = null)
    {
        _configStore = configStore;
        _modeLabel = modeLabel;
        _rssCache = new RssJsLocalCache(configStore.RssCacheDirectory);
        _config = configStore.LoadConfig();
        _logCollector = new LogTailCollector(configStore.PluginStateDirectory);
        _logCollector.ScreenshotCaptured += OnScreenshotCaptured;
        _httpClient = BuildHttpClient(_config);
        _httpFingerprint = BuildProxyFingerprint(_config);
        _syncClient = injectedClient ?? new DualChannelSyncClient(GetActiveHttpClient);
        _status = configStore.LoadPluginStatus();
        _status.Pid = Environment.ProcessId;
        _status.Mode = modeLabel;
        _status.Running = true;
        _configStore.SavePluginStatus(_status);
    }

    public SyncPluginRuntimeStatus CurrentStatus => _status;
    public DesktopConfig CurrentConfig => _config;
    public LogTailCollector LogCollector => _logCollector;

    public void ReloadConfig()
    {
        DesktopConfig next = _configStore.LoadConfig();
        _config = next;
        string fp = BuildProxyFingerprint(next);
        lock (_httpLock)
        {
            if (!string.Equals(fp, _httpFingerprint, StringComparison.Ordinal))
            {
                HttpClient old = _httpClient;
                _httpClient = BuildHttpClient(next);
                _httpFingerprint = fp;
                try { old.Dispose(); } catch { /* ignore */ }
            }
        }
    }

    public async Task<DualChannelCycleReport> RunParallelSyncCycleAsync(CancellationToken ct)
    {
        await _cycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ReloadConfig();
            var report = new DualChannelCycleReport
            {
                SyncIntervalSeconds = _config.SyncIntervalSeconds,
                WebSyncIntervalSeconds = _config.WebSyncIntervalSeconds,
                DeviceName = _config.DeviceName
            };
            if (!_config.IsConfigured)
            {
                return report;
            }

            // Collect incremental VRChat output_log_*.txt entries before launching parallel channels.
            try
            {
                string logDir = string.IsNullOrWhiteSpace(_config.VrChatLogDirectory)
                    ? LogTailCollector.ResolveDefaultVrChatLogDirectory()
                    : _config.VrChatLogDirectory.Trim();
                if (!string.IsNullOrWhiteSpace(logDir))
                {
                    _logCollector.PollLogDirectory(logDir);
                }
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "LogTailCollector poll failed.");
            }

            var (vrcRunning, vrcStartedAt, steamRunning, steamStartedAt) = ProbeLocalProcesses();
            LogTailCollector.LiveRoomSnapshot room = _logCollector.SnapshotLiveRoomState();
            var liveState = new LiveAgentState
            {
                VrcRunning = vrcRunning,
                VrcStartedAt = vrcStartedAt?.ToString("O"),
                SteamVrRunning = steamRunning,
                SteamVrStartedAt = steamStartedAt?.ToString("O"),
                CurrentLocation = room.CurrentLocation,
                CurrentWorldId = room.CurrentWorldId,
                CurrentWorldName = room.CurrentWorldName,
                PlayerCount = room.CurrentPlayerCount,
                CurrentPlayers = room.PlayerDetails,
                AgentVersion = DualChannelSyncClient.PluginVersion,
                OfflineQueueCount = _logCollector.OfflineQueueCount
            };

            // Execute Write (Upload) and Read (Pull + RSS .js Chunks) simultaneously on independent HTTP requests.
            Task uploadTask = RunUploadChannelAsync(_config, liveState, report, ct);
            Task pullTask = RunPullAndRssChannelAsync(_config, report, ct);
            await Task.WhenAll(uploadTask, pullTask).ConfigureAwait(false);

            UpdateAndPersistStatus(report);
            return report;
        }
        finally
        {
            _cycleGate.Release();
        }
    }

    private (bool VrcRunning, DateTimeOffset? VrcStartedAt, bool SteamRunning, DateTimeOffset? SteamStartedAt) ProbeLocalProcesses()
    {
        if (!OperatingSystem.IsWindows())
        {
            return (false, null, false, null);
        }

        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        var vrcStarts = new List<DateTimeOffset>();
        bool vrcRunning = false;
        foreach (Process p in Process.GetProcessesByName("VRChat"))
        {
            try
            {
                vrcRunning = true;
                vrcStarts.Add(new DateTimeOffset(p.StartTime.ToUniversalTime(), TimeSpan.Zero));
            }
            catch
            {
                // Access denied on elevated process StartTime is non-fatal
            }
            finally
            {
                p.Dispose();
            }
        }
        _lastVrcStartUtc = vrcRunning
            ? LiveAgentState.SelectEarliestStartTimeUtc(vrcStarts, _lastVrcStartUtc, nowUtc)
            : null;

        var steamStarts = new List<DateTimeOffset>();
        bool steamRunning = false;
        foreach (string procName in new[] { "vrserver", "vrmonitor" })
        {
            foreach (Process p in Process.GetProcessesByName(procName))
            {
                try
                {
                    steamRunning = true;
                    steamStarts.Add(new DateTimeOffset(p.StartTime.ToUniversalTime(), TimeSpan.Zero));
                }
                catch
                {
                    // Non-fatal
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
        _lastSteamStartUtc = steamRunning
            ? LiveAgentState.SelectEarliestStartTimeUtc(steamStarts, _lastSteamStartUtc, nowUtc)
            : null;

        return (vrcRunning, _lastVrcStartUtc, steamRunning, _lastSteamStartUtc);
    }

    private async Task RunUploadChannelAsync(
        DesktopConfig cfg,
        LiveAgentState liveState,
        DualChannelCycleReport report,
        CancellationToken ct)
    {
        try
        {
            int batchesSent = 0;
            bool stateSent = false;

            while (batchesSent < MaxUploadBatchesPerCycle)
            {
                ct.ThrowIfCancellationRequested();
                var (peeked, headSeq) = _logCollector.PeekBatchWithSeq(DualChannelSyncClient.MaxUploadEventsPerRequest);
                var (batchEvents, consumed) = DualChannelSyncClient.SliceEventsForSub10msBudget(
                    peeked,
                    DualChannelSyncClient.MaxUploadEventsPerRequest,
                    DualChannelSyncClient.MaxUploadPayloadBytes);

                bool isLastPlannedBatch = consumed == 0 ||
                    _logCollector.OfflineQueueCount <= consumed ||
                    batchesSent + 1 >= MaxUploadBatchesPerCycle;

                if (consumed == 0 && stateSent)
                {
                    break;
                }

                LogCursorState? cursor = isLastPlannedBatch ? _logCollector.SnapshotCursor() : null;
                LiveAgentState? statePayload = isLastPlannedBatch ? liveState : null;

                var (uploadRes, reqs) = await _syncClient
                    .UploadBatchWithSplitFallbackAsync(cfg, batchEvents, cursor, statePayload, batchesSent, ct)
                    .ConfigureAwait(false);

                if (consumed > 0)
                {
                    _logCollector.AcknowledgeBatch(consumed, headSeq);
                }

                batchesSent++;
                report.UploadBatches += reqs;
                report.UploadedEvents += uploadRes.Accepted;
                if (isLastPlannedBatch)
                {
                    stateSent = true;
                }
                if (!string.IsNullOrWhiteSpace(uploadRes.DeviceName))
                {
                    report.DeviceName = uploadRes.DeviceName;
                }
                if (consumed == 0 || _logCollector.OfflineQueueCount == 0)
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            report.UploadError = ex.Message;
            Log.Warn(ex, "Upload channel failed.");
        }
    }

    private async Task RunPullAndRssChannelAsync(
        DesktopConfig cfg,
        DualChannelCycleReport report,
        CancellationToken ct)
    {
        try
        {
            string cloudRssSyncedAt = string.Empty;
            var commands = new List<PendingRemoteCommand>();

            for (int loop = 0; loop < MaxCommandPullLoopsPerCycle; loop++)
            {
                ct.ThrowIfCancellationRequested();
                SplitPullResponse pull = await _syncClient.PullControlAsync(cfg, claimCommands: true, ct).ConfigureAwait(false);
                report.PullRequests++;
                report.SyncIntervalSeconds = SyncScheduleGate.ClampInterval(pull.SyncIntervalSeconds);
                report.WebSyncIntervalSeconds = Math.Clamp(pull.WebSyncIntervalSeconds <= 0 ? 300 : pull.WebSyncIntervalSeconds, 60, 3600);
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
            RssPullSummary rssRes = await _syncClient
                .PullRssJsToCacheAsync(cfg, _rssCache, cloudRssSyncedAt, ct)
                .ConfigureAwait(false);
            report.RssRequests += rssRes.RequestsIssued;
            report.RssCachedChunks = rssRes.CachedChunkCount;
            report.RssSyncedAt = rssRes.SyncedAt;

            foreach (PendingRemoteCommand cmd in commands)
            {
                ct.ThrowIfCancellationRequested();
                CommandExecutionResult execResult = ExecuteAllowedCommand(cmd);
                report.CommandsExecuted++;
                try
                {
                    await _syncClient.ReportCommandResultAsync(cfg, execResult, ct).ConfigureAwait(false);
                }
                catch (Exception reportEx)
                {
                    Log.Warn(reportEx, "Failed to report result for command {CmdId}.", cmd.CmdId);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            report.PullError = ex.Message;
            Log.Warn(ex, "Pull/RSS channel failed.");
        }
    }

    private CommandExecutionResult ExecuteAllowedCommand(PendingRemoteCommand cmd)
    {
        try
        {
            switch (cmd.Action)
            {
                case "sync_now":
                    return new CommandExecutionResult { CmdId = cmd.CmdId, Status = "succeeded", Message = "Sync acknowledged" };

                case "launch_vrc":
                    string launchUrl = cmd.Params.TryGetValue("launchUrl", out object? rawUrl)
                        ? (rawUrl?.ToString() ?? string.Empty).Trim()
                        : string.Empty;
                    if (!SafeVrcLaunchRegex.IsMatch(launchUrl) || !launchUrl.Contains("id=wrld_", StringComparison.Ordinal))
                    {
                        return new CommandExecutionResult { CmdId = cmd.CmdId, Status = "failed", Message = "Invalid vrchat://launch URL." };
                    }
                    if (OperatingSystem.IsWindows())
                    {
                        Process.Start(new ProcessStartInfo(launchUrl) { UseShellExecute = true });
                    }
                    return new CommandExecutionResult { CmdId = cmd.CmdId, Status = "succeeded", Message = "Launched VRChat URI" };

                case "quit_vrc":
                    if (OperatingSystem.IsWindows())
                    {
                        foreach (Process proc in Process.GetProcessesByName("VRChat"))
                        {
                            try { proc.CloseMainWindow(); } catch { /* ignore */ }
                            finally { proc.Dispose(); }
                        }
                    }
                    return new CommandExecutionResult { CmdId = cmd.CmdId, Status = "succeeded", Message = "Signaled VRChat to close" };

                default:
                    return new CommandExecutionResult
                    {
                        CmdId = cmd.CmdId,
                        Status = "failed",
                        Message = $"Action '{cmd.Action}' is not supported by lightweight sync plugin."
                    };
            }
        }
        catch (Exception ex)
        {
            return new CommandExecutionResult
            {
                CmdId = cmd.CmdId,
                Status = "failed",
                Message = ex.Message
            };
        }
    }

    private void UpdateAndPersistStatus(DualChannelCycleReport report)
    {
        string nowIso = DateTimeOffset.UtcNow.ToString("O");
        _status.Pid = Environment.ProcessId;
        _status.Mode = _modeLabel;
        _status.Running = true;
        if (string.IsNullOrEmpty(report.UploadError) && report.UploadBatches > 0)
        {
            _status.LastUploadAt = nowIso;
            _status.LastUploadBatches = report.UploadBatches;
            _status.LastUploadedEvents = report.UploadedEvents;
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

        string? combinedError = report.UploadError ?? report.PullError;
        _status.LastError = combinedError ?? string.Empty;
        _configStore.SavePluginStatus(_status);

        if (_config.SyncIntervalSeconds != report.SyncIntervalSeconds ||
            _config.WebSyncIntervalSeconds != report.WebSyncIntervalSeconds ||
            (!string.IsNullOrWhiteSpace(report.DeviceName) && !string.Equals(_config.DeviceName, report.DeviceName, StringComparison.Ordinal)))
        {
            _config.SyncIntervalSeconds = report.SyncIntervalSeconds;
            _config.WebSyncIntervalSeconds = report.WebSyncIntervalSeconds;
            if (!string.IsNullOrWhiteSpace(report.DeviceName))
            {
                _config.DeviceName = report.DeviceName;
            }
            try { _configStore.SaveConfig(_config); } catch { /* ignore concurrent save */ }
        }
    }

    private void OnScreenshotCaptured(GameLogEventItem item)
    {
        if (!_config.WritePngMetadata || string.IsNullOrWhiteSpace(item.LocalScreenshotPath))
        {
            return;
        }
        string localPath = item.LocalScreenshotPath;
        LogTailCollector.LiveRoomSnapshot? room = item.CapturedRoomSnapshot ?? _logCollector.SnapshotLiveRoomState();
        _ = Task.Run(async () =>
        {
            try
            {
                // Brief grace delay so VRChat finishes flushing & closing the PNG file handle.
                await Task.Delay(350).ConfigureAwait(false);
                if (LightweightPngMetadataWriter.TryWriteVrcxMetadata(localPath, room))
                {
                    Log.Debug("Embedded VRCX PNG metadata into {Path}", localPath);
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "PNG metadata embedding skipped for {Path}", localPath);
            }
        });
    }

    public void MarkStopped()
    {
        try
        {
            _status.Running = false;
            _configStore.SavePluginStatus(_status);
        }
        catch
        {
            // Ignore shutdown status errors
        }
    }

    private HttpClient GetActiveHttpClient()
    {
        lock (_httpLock)
        {
            return _httpClient;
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
        _logCollector.ScreenshotCaptured -= OnScreenshotCaptured;
        MarkStopped();
        _cycleGate.Dispose();
        lock (_httpLock)
        {
            try { _httpClient.Dispose(); } catch { /* ignore */ }
        }
    }
}
