using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using VRCX.Agent.Platform;
using VRCX.Desktop.Shared;

namespace VRCX.SyncPlugin;

/// <summary>
/// Ultra-lightweight WinForms message loop hosting the built-in companion sync + real-time OSC engine,
/// optional system tray icon (`--background`/`--autostart`), parent-PID watcher (`--attached-pid`),
/// adaptive fast GameLog/process watch (3s running / 10s idle), and cross-process wake events.
/// </summary>
internal sealed class PluginTrayContext : ApplicationContext
{
    private readonly DesktopConfigStore _configStore;
    private readonly SplitSyncCoordinator _coordinator;
    private readonly bool _showTrayIcon;
    private readonly int? _attachedDesktopPid;
    private readonly SynchronizationContext? _uiSyncContext;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);

    private NotifyIcon? _trayIcon;
    private ToolStripMenuItem? _statusItem;
    private ToolStripMenuItem? _oscStatusItem;
    private EventWaitHandle? _syncNowEvent;
    private EventWaitHandle? _configReloadEvent;
    private EventWaitHandle? _shutdownEvent;
    private Task? _syncLoopTask;
    private Task? _fastWatchTask;
    private Task? _ipcWatchTask;
    private Task? _parentWatchTask;
    private long _lastUrgentWakeMonoMs;
    private int _urgentDirty;
    private int _urgentFlushScheduled;
    private int _exitRequested;
    private int _completedCycles;

    public PluginTrayContext(
        DesktopConfigStore configStore,
        string modeLabel,
        bool showTrayIcon,
        int? attachedDesktopPid)
    {
        _configStore = configStore;
        _showTrayIcon = showTrayIcon;
        _attachedDesktopPid = attachedDesktopPid;
        _uiSyncContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _coordinator = new SplitSyncCoordinator(configStore, modeLabel);
        _coordinator.WorldStateChanged += OnWorldStateChanged;

        if (_showTrayIcon)
        {
            InitializeTrayIcon();
        }

        StartEventListeners();
        _coordinator.StartCompanionRealtime(_cts.Token);
        _syncLoopTask = Task.Run(() => RunSyncLoopAsync(_cts.Token));
        _fastWatchTask = Task.Run(() => RunFastLocalWatchLoopAsync(_cts.Token));

        if (_attachedDesktopPid.HasValue && _attachedDesktopPid.Value > 0)
        {
            _parentWatchTask = Task.Run(() => WatchAttachedDesktopPidAsync(_attachedDesktopPid.Value, _cts.Token));
        }
    }

    private void InitializeTrayIcon()
    {
        var menu = new ContextMenuStrip();
        _statusItem = new ToolStripMenuItem("云VRCXD 内置伴侣同步插件：就绪") { Enabled = false };
        _oscStatusItem = new ToolStripMenuItem("OSC 实时通道：等待连接") { Enabled = false };
        var syncNowItem = new ToolStripMenuItem("立即同步（日志上传 + RSS 拉取）", null, (_, _) => TriggerWake());
        var openDesktopItem = new ToolStripMenuItem("打开 云VRCXD", null, (_, _) => LaunchDesktopMainApp());
        var exitItem = new ToolStripMenuItem("退出后台同步插件", null, (_, _) => RequestExit());

        menu.Items.Add(_statusItem);
        menu.Items.Add(_oscStatusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(syncNowItem);
        menu.Items.Add(openDesktopItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        Icon icon = LoadTrayIcon();
        _trayIcon = new NotifyIcon
        {
            Icon = icon,
            Text = "云VRCXD 轻量内置伴侣与 OSC 插件",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => LaunchDesktopMainApp();
    }

    private static Icon LoadTrayIcon()
    {
        try
        {
            string exeDir = AppContext.BaseDirectory;
            string icoPath = Path.Combine(exeDir, "VRCX.ico");
            if (File.Exists(icoPath))
            {
                return new Icon(icoPath);
            }
            string? processPath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(processPath) && File.Exists(processPath))
            {
                Icon? extracted = Icon.ExtractAssociatedIcon(processPath);
                if (extracted != null) return extracted;
            }
        }
        catch
        {
            // Fall back to system application icon
        }
        return SystemIcons.Application;
    }

    private void StartEventListeners()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            _syncNowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, DesktopConfigStore.PluginSyncNowEventName);
            _configReloadEvent = new EventWaitHandle(false, EventResetMode.AutoReset, DesktopConfigStore.PluginConfigReloadEventName);
            _shutdownEvent = new EventWaitHandle(false, EventResetMode.ManualReset, DesktopConfigStore.PluginShutdownEventName);

            _ipcWatchTask = Task.Run(() =>
            {
                WaitHandle[] handles = { _syncNowEvent, _configReloadEvent, _shutdownEvent, _cts.Token.WaitHandle };
                while (!_cts.IsCancellationRequested)
                {
                    int idx = WaitHandle.WaitAny(handles);
                    if (idx == 0)
                    {
                        TriggerWake();
                    }
                    else if (idx == 1)
                    {
                        _coordinator.ReloadConfig(force: true);
                        TriggerWake();
                    }
                    else if (idx == 2 || idx == 3)
                    {
                        RequestExit();
                        break;
                    }
                }
            });
        }
        catch
        {
            // Continue without named events if OS restricts creation
        }
    }

    private async Task RunFastLocalWatchLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            bool vrcRunning = false;
            try
            {
                var (processChanged, running) = _coordinator.PollLocalStateAndLogsOnce();
                vrcRunning = running;
                if (processChanged)
                {
                    TriggerDebouncedUrgentWake(minGapMs: _coordinator.IsStandaloneServer ? 1_000 : 5_000);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Ignore transient OS probe failures
            }

            bool standalone = _coordinator.IsStandaloneServer;
            int delayMs = vrcRunning
                ? (standalone ? 1_000 : 3_000)
                : (standalone ? 5_000 : 10_000);
            try
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private void OnWorldStateChanged()
    {
        TriggerDebouncedUrgentWake(minGapMs: _coordinator.IsStandaloneServer ? 1_000 : 10_000);
    }

    private void TriggerDebouncedUrgentWake(long minGapMs)
    {
        if (_cts.IsCancellationRequested) return;
        long now = Environment.TickCount64;
        long prev = Interlocked.Read(ref _lastUrgentWakeMonoMs);
        long remaining = minGapMs - (now - prev);
        if (remaining > 0)
        {
            // Never drop trailing world/player transitions during throttle window: schedule a single deferred flush.
            Interlocked.Exchange(ref _urgentDirty, 1);
            if (Interlocked.CompareExchange(ref _urgentFlushScheduled, 1, 0) == 0)
            {
                CancellationToken ct = _cts.Token;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay((int)Math.Clamp(remaining, 250, minGapMs), ct).ConfigureAwait(false);
                    }
                    catch { /* ignore cancellation */ }
                    finally
                    {
                        Interlocked.Exchange(ref _urgentFlushScheduled, 0);
                    }
                    if (!ct.IsCancellationRequested && Interlocked.Exchange(ref _urgentDirty, 0) == 1)
                    {
                        Interlocked.Exchange(ref _lastUrgentWakeMonoMs, Environment.TickCount64);
                        TriggerWake();
                    }
                });
            }
            return;
        }
        if (Interlocked.CompareExchange(ref _lastUrgentWakeMonoMs, now, prev) == prev)
        {
            Interlocked.Exchange(ref _urgentDirty, 0);
            TriggerWake();
        }
    }

    private async Task RunSyncLoopAsync(CancellationToken ct)
    {
        // Trigger an immediate initial parallel sync shortly after boot
        await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        int consecutiveFastDrains = 0;

        while (!ct.IsCancellationRequested)
        {
            // Drain any stale boot/pre-cycle wake token so a fast-watch event at T=0 never causes immediate double-sync.
            while (_wakeSignal.CurrentCount > 0)
            {
                try { if (!_wakeSignal.Wait(0)) break; } catch { break; }
            }
            Interlocked.Exchange(ref _urgentDirty, 0);
            Interlocked.Exchange(ref _lastUrgentWakeMonoMs, Environment.TickCount64);

            DualChannelCycleReport? report = null;
            int liveBefore = _coordinator.LogCollector.LiveQueueCount;
            try
            {
                report = await _coordinator.RunParallelSyncCycleAsync(ct).ConfigureAwait(false);
                UpdateTrayStatus(report);
                _completedCycles++;
                if (_completedCycles % 5 == 0)
                {
                    LocalProcessMonitor.TryTrimWorkingSet(compactLoh: false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Transient error already captured in status
            }

            DesktopConfig cfg = _coordinator.CurrentConfig;
            int effectiveLiveBefore = Math.Max(liveBefore, report?.LiveQueueBeforeUpload ?? 0);
            int intervalSec = SplitSyncCoordinator.ComputeNextSyncIntervalSeconds(
                report,
                effectiveLiveBefore,
                _coordinator.LogCollector.LiveQueueCount,
                _coordinator.CurrentStatus.SyncIntervalSeconds,
                cfg.IsConfigured && cfg.CanRunSyncKey,
                consecutiveFastDrains,
                out consecutiveFastDrains);
            try
            {
                await _wakeSignal.WaitAsync(TimeSpan.FromSeconds(intervalSec), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task WatchAttachedDesktopPidAsync(int pid, CancellationToken ct)
    {
        try
        {
            using Process parent = Process.GetProcessById(pid);
            await parent.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            // Parent process already exited
        }
        RequestExit();
    }

    private void UpdateTrayStatus(DualChannelCycleReport report)
    {
        if (_statusItem == null || _trayIcon == null) return;
        string summary;
        if (report.YieldingToStandaloneAgent)
        {
            summary = $"已避让 VRCXD 伴侣 | RSS 缓存 {report.RssCachedChunks} 片";
        }
        else if (!string.IsNullOrEmpty(report.UploadError ?? report.PullError))
        {
            summary = $"同步异常：{report.UploadError ?? report.PullError}";
        }
        else
        {
            summary = $"已同步 | 上传 {report.UploadedEvents} 条 | RSS 缓存 {report.RssCachedChunks} 片";
        }

        string oscText;
        if (report.YieldingToStandaloneAgent)
        {
            oscText = "OSC 通道：由独立伴侣 VRCXD 接管";
        }
        else if (!string.IsNullOrWhiteSpace(report.OscListenError))
        {
            oscText = $"OSC 监听端口冲突：{report.OscListenError}";
        }
        else if (report.OscRealtimeConnected)
        {
            oscText = report.OscListening
                ? "OSC 实时已连（双向收发中）"
                : "OSC 实时已连（云端直推就绪）";
        }
        else
        {
            oscText = "OSC 实时重连中（HTTP 轮询保底）";
        }

        string safeSummary = summary.Length > 60 ? summary.Substring(0, 60) + "…" : summary;
        string safeOsc = oscText.Length > 60 ? oscText.Substring(0, 60) + "…" : oscText;

        void ApplyOnUi()
        {
            try
            {
                if (_statusItem != null) _statusItem.Text = safeSummary;
                if (_oscStatusItem != null) _oscStatusItem.Text = safeOsc;
            }
            catch
            {
                // Ignore tray UI disposal race
            }
        }

        // Dispatch via captured WinForms SynchronizationContext (works even before ContextMenuStrip handle is created).
        if (_uiSyncContext != null)
        {
            try { _uiSyncContext.Post(_ => ApplyOnUi(), null); } catch { /* ignore */ }
        }
        else
        {
            ApplyOnUi();
        }
    }

    private void LaunchDesktopMainApp()
    {
        try
        {
            // First try waking an already-running desktop window
            if (OperatingSystem.IsWindows() &&
                EventWaitHandle.TryOpenExisting(DesktopConfigStore.DesktopShowWindowEventName, out EventWaitHandle? showEv))
            {
                using (showEv)
                {
                    showEv.Set();
                    return;
                }
            }

            // Locate parent 云VRCXD.exe (plugin sits in <appDir>\plugins\VRCX.SyncPlugin.exe or <appDir>\; keep legacy fallback)
            string pluginDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string parentDir = Directory.GetParent(pluginDir)?.FullName ?? pluginDir;
            string[] candidates =
            {
                Path.Combine(pluginDir, "云VRCXD.exe"),
                Path.Combine(parentDir, "云VRCXD.exe"),
                Path.Combine(pluginDir, "VRCX.Desktop.exe"),
                Path.Combine(parentDir, "VRCX.Desktop.exe")
            };
            foreach (string candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    Process.Start(new ProcessStartInfo(candidate) { UseShellExecute = true });
                    return;
                }
            }
        }
        catch
        {
            // Ignore launch failures
        }
    }

    private void TriggerWake()
    {
        if (_wakeSignal.CurrentCount == 0)
        {
            try { _wakeSignal.Release(); } catch { /* ignore */ }
        }
    }

    private void RequestExit()
    {
        if (Interlocked.Exchange(ref _exitRequested, 1) != 0) return;
        try
        {
            if (!_cts.IsCancellationRequested)
            {
                _cts.Cancel();
            }
            TriggerWake();
        }
        catch { /* ignore */ }

        if (_uiSyncContext != null)
        {
            try
            {
                _uiSyncContext.Post(_ =>
                {
                    try { ExitThread(); } catch { /* ignore */ }
                }, null);
                return;
            }
            catch { /* fall through */ }
        }

        try { ExitThread(); } catch { /* ignore */ }
    }

    protected override void ExitThreadCore()
    {
        _coordinator.WorldStateChanged -= OnWorldStateChanged;
        try
        {
            if (!_cts.IsCancellationRequested)
            {
                _cts.Cancel();
            }
            TriggerWake();
        }
        catch { /* ignore */ }

        // Bounded graceful join of background workers before disposing synchronization handles & coordinator.
        var activeTasks = new System.Collections.Generic.List<Task>(4);
        if (_syncLoopTask != null) activeTasks.Add(_syncLoopTask);
        if (_fastWatchTask != null) activeTasks.Add(_fastWatchTask);
        if (_ipcWatchTask != null) activeTasks.Add(_ipcWatchTask);
        if (_parentWatchTask != null) activeTasks.Add(_parentWatchTask);
        if (activeTasks.Count > 0)
        {
            try { Task.WhenAll(activeTasks).Wait(TimeSpan.FromMilliseconds(1500)); } catch { /* ignore */ }
        }

        if (_trayIcon != null)
        {
            try
            {
                _trayIcon.Visible = false;
                _trayIcon.ContextMenuStrip?.Dispose();
                _trayIcon.Dispose();
            }
            catch { /* ignore */ }
            _trayIcon = null;
        }
        try { _coordinator.Dispose(); } catch { /* ignore */ }
        try { _syncNowEvent?.Dispose(); } catch { /* ignore */ }
        try { _configReloadEvent?.Dispose(); } catch { /* ignore */ }
        try { _shutdownEvent?.Dispose(); } catch { /* ignore */ }
        try { _wakeSignal.Dispose(); } catch { /* ignore */ }
        try { _cts.Dispose(); } catch { /* ignore */ }
        base.ExitThreadCore();
    }
}
