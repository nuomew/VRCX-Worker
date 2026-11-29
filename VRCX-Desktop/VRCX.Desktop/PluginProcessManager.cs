using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using VRCX.Desktop.Shared;

namespace VRCX.Desktop;

/// <summary>
/// Manages the lifecycle and Windows startup registration of the built-in ultra-lightweight
/// `plugins\VRCX.SyncPlugin.exe`:
/// - Mode 1 (`on_open`): launches plugin with `--attached-pid <desktopPid>` when desktop opens;
///   plugin exits cleanly when desktop closes and startup registration is removed.
/// - Mode 2 (`background_autostart`): delegates to plugin `--register-autostart` and starts it in
///   independent `--background --autostart` mode so it keeps syncing even after desktop closes.
/// </summary>
public sealed class PluginProcessManager
{
    private readonly DesktopConfigStore _configStore;
    private readonly string _appBaseDir;

    public PluginProcessManager(DesktopConfigStore configStore, string? appBaseDir = null)
    {
        _configStore = configStore;
        _appBaseDir = string.IsNullOrWhiteSpace(appBaseDir) ? AppContext.BaseDirectory : appBaseDir;
    }

    public string? ResolvePluginExecutablePath()
    {
        string[] candidates =
        {
            Path.Combine(_appBaseDir, "plugins", "VRCX.SyncPlugin.exe"),
            Path.Combine(_appBaseDir, "VRCX.SyncPlugin.exe")
        };
        foreach (string path in candidates)
        {
            if (File.Exists(path))
            {
                return Path.GetFullPath(path);
            }
        }
        return null;
    }

    public bool IsPluginRunning()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        try
        {
            if (Mutex.TryOpenExisting(DesktopConfigStore.PluginMutexName, out Mutex? existing))
            {
                existing.Dispose();
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public bool IsAutoStartRegistered()
    {
        return DesktopAutoStartManager.IsPluginAutoStartRegistered();
    }

    /// <summary>
    /// Reconciles the built-in sync plugin process & Windows startup registration with <paramref name="config"/>.
    /// </summary>
    public void ApplySyncMode(DesktopConfig config, bool forceRestart = false)
    {
        string mode = config.EffectiveSyncMode;
        string? pluginExe = ResolvePluginExecutablePath();

        if (mode == DesktopSyncModes.BackgroundAutoStart)
        {
            if (!config.CanRunSyncKey || string.IsNullOrWhiteSpace(pluginExe))
            {
                DesktopAutoStartManager.SetPluginAutoStart(false);
                if (IsPluginRunning())
                {
                    StopRunningPluginAndWait(TimeSpan.FromSeconds(2));
                }
                return;
            }
            DesktopAutoStartManager.SetPluginAutoStart(true, pluginExe);

            SyncPluginRuntimeStatus prev = _configStore.LoadPluginStatus();
            bool runningAsDifferentMode = IsPluginRunning() &&
                !string.Equals(prev.Mode, DesktopSyncModes.BackgroundAutoStart, StringComparison.OrdinalIgnoreCase);

            if (forceRestart || runningAsDifferentMode)
            {
                StopRunningPluginAndWait(TimeSpan.FromSeconds(3));
            }
            if (!IsPluginRunning())
            {
                LaunchPlugin(pluginExe, "--background --autostart");
            }
            else
            {
                SignalPluginEvent(DesktopConfigStore.PluginConfigReloadEventName);
            }
            return;
        }

        // Mode 1: On-Open sync — remove Windows auto-start registration
        DesktopAutoStartManager.SetPluginAutoStart(false);

        if (!config.CanRunSyncKey || string.IsNullOrWhiteSpace(pluginExe))
        {
            if (IsPluginRunning())
            {
                StopRunningPluginAndWait(TimeSpan.FromSeconds(2));
            }
            return;
        }

        SyncPluginRuntimeStatus current = _configStore.LoadPluginStatus();
        bool wasBackground = IsPluginRunning() &&
            string.Equals(current.Mode, DesktopSyncModes.BackgroundAutoStart, StringComparison.OrdinalIgnoreCase);

        if (forceRestart || wasBackground)
        {
            StopRunningPluginAndWait(TimeSpan.FromSeconds(3));
        }

        if (!IsPluginRunning())
        {
            LaunchPlugin(pluginExe, $"--attached-pid {Environment.ProcessId}");
        }
        else
        {
            SignalPluginEvent(DesktopConfigStore.PluginConfigReloadEventName);
        }
    }

    public void SignalSyncNow()
    {
        if (!SignalPluginEvent(DesktopConfigStore.PluginSyncNowEventName))
        {
            // If plugin wasn't running yet and Sync Key is ready, bring it up cleanly.
            DesktopConfig cfg = _configStore.LoadConfig();
            if (cfg.CanRunSyncKey)
            {
                ApplySyncMode(cfg, forceRestart: false);
            }
        }
    }

    public void SignalConfigReload()
    {
        SignalPluginEvent(DesktopConfigStore.PluginConfigReloadEventName);
    }

    public void OnDesktopClosing(DesktopConfig config)
    {
        // In Mode 2 (background_autostart), intentionally keep VRCX.SyncPlugin.exe running after desktop closes!
        if (config.EffectiveSyncMode == DesktopSyncModes.BackgroundAutoStart)
        {
            return;
        }
        // In Mode 1 (on_open), gracefully ask the attached sync plugin to exit immediately.
        SignalPluginEvent(DesktopConfigStore.PluginShutdownEventName);
    }

    private void StopRunningPluginAndWait(TimeSpan timeout)
    {
        SignalPluginEvent(DesktopConfigStore.PluginShutdownEventName);
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && IsPluginRunning())
        {
            Thread.Sleep(100);
        }
    }

    private void LaunchPlugin(string pluginExe, string arguments)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        try
        {
            string fullArgs = $"{arguments} --data-dir \"{_configStore.DataDirectory}\"";
            var psi = new ProcessStartInfo
            {
                FileName = pluginExe,
                Arguments = fullArgs,
                WorkingDirectory = Path.GetDirectoryName(pluginExe) ?? _appBaseDir,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            Process.Start(psi);
        }
        catch
        {
            // Non-fatal if plugin launch fails in restricted environment
        }
    }

    private static bool SignalPluginEvent(string eventName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        try
        {
            if (EventWaitHandle.TryOpenExisting(eventName, out EventWaitHandle? handle))
            {
                using (handle)
                {
                    handle.Set();
                    return true;
                }
            }
        }
        catch
        {
            // Ignore when plugin is not running
        }
        return false;
    }
}
