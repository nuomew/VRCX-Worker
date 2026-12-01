using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using VRCX.Desktop.Shared;

namespace VRCX.SyncPlugin;

/// <summary>
/// Ultra-lightweight WinForms message loop hosting the background sync loop, optional system tray icon
/// (for `--background`/`--autostart` mode), parent-PID watcher (for `--attached-pid` mode),
/// and cross-process wake events (`SyncNow`, `ConfigReload`, `Shutdown`).
/// </summary>
internal sealed class PluginTrayContext : ApplicationContext
{
    private readonly DesktopConfigStore _configStore;
    private readonly SplitSyncCoordinator _coordinator;
    private readonly bool _showTrayIcon;
    private readonly int? _attachedDesktopPid;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);

    private NotifyIcon? _trayIcon;
    private ToolStripMenuItem? _statusItem;
    private EventWaitHandle? _syncNowEvent;
    private EventWaitHandle? _configReloadEvent;
    private EventWaitHandle? _shutdownEvent;
    private Task? _syncLoopTask;
    private Task? _ipcWatchTask;
    private Task? _parentWatchTask;

    public PluginTrayContext(
        DesktopConfigStore configStore,
        string modeLabel,
        bool showTrayIcon,
        int? attachedDesktopPid)
    {
        _configStore = configStore;
        _showTrayIcon = showTrayIcon;
        _attachedDesktopPid = attachedDesktopPid;
        _coordinator = new SplitSyncCoordinator(configStore, modeLabel);

        if (_showTrayIcon)
        {
            InitializeTrayIcon();
        }

        StartEventListeners();
        _syncLoopTask = Task.Run(() => RunSyncLoopAsync(_cts.Token));

        if (_attachedDesktopPid.HasValue && _attachedDesktopPid.Value > 0)
        {
            _parentWatchTask = Task.Run(() => WatchAttachedDesktopPidAsync(_attachedDesktopPid.Value, _cts.Token));
        }
    }

    private void InitializeTrayIcon()
    {
        var menu = new ContextMenuStrip();
        _statusItem = new ToolStripMenuItem("云VRCXD 后台同步插件：就绪") { Enabled = false };
        var syncNowItem = new ToolStripMenuItem("立即同步（并行上传 + RSS 拉取）", null, (_, _) => TriggerWake());
        var openDesktopItem = new ToolStripMenuItem("打开 云VRCXD", null, (_, _) => LaunchDesktopMainApp());
        var exitItem = new ToolStripMenuItem("退出后台同步插件", null, (_, _) => RequestExit());

        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(syncNowItem);
        menu.Items.Add(openDesktopItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        Icon icon = LoadTrayIcon();
        _trayIcon = new NotifyIcon
        {
            Icon = icon,
            Text = "云VRCXD 轻量后台同步插件",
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
                        _coordinator.ReloadConfig();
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

    private async Task RunSyncLoopAsync(CancellationToken ct)
    {
        // Trigger an immediate initial parallel sync shortly after boot
        await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                DualChannelCycleReport report = await _coordinator.RunParallelSyncCycleAsync(ct).ConfigureAwait(false);
                UpdateTrayStatus(report);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Transient error already captured in status
            }

            int intervalSec = Math.Clamp(_coordinator.CurrentStatus.SyncIntervalSeconds, 30, 3600);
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
        string summary = !string.IsNullOrEmpty(report.UploadError ?? report.PullError)
            ? $"同步异常：{report.UploadError ?? report.PullError}"
            : $"已同步 | 上传 {report.UploadedEvents} 条 | RSS 缓存 {report.RssCachedChunks} 片";

        try
        {
            _trayIcon.ContextMenuStrip?.BeginInvoke(() =>
            {
                if (_statusItem != null)
                {
                    _statusItem.Text = summary.Length > 60 ? summary.Substring(0, 60) + "…" : summary;
                }
            });
        }
        catch
        {
            // Ignore tray UI disposal race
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
        if (!_cts.IsCancellationRequested)
        {
            _cts.Cancel();
        }
        try
        {
            ExitThread();
        }
        catch
        {
            // Ignore duplicate exit calls
        }
    }

    protected override void ExitThreadCore()
    {
        if (!_cts.IsCancellationRequested)
        {
            _cts.Cancel();
        }
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        _coordinator.Dispose();
        _syncNowEvent?.Dispose();
        _configReloadEvent?.Dispose();
        _shutdownEvent?.Dispose();
        _wakeSignal.Dispose();
        _cts.Dispose();
        base.ExitThreadCore();
    }
}
